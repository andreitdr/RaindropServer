using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels;

/// <summary>A heading channels are grouped under. Every member sees every category.</summary>
/// <param name="CategoryId">The server-generated id.</param>
/// <param name="Name">What it is called; categories need not have different names.</param>
/// <param name="Position">Its place among the categories, lowest first; ties go by name.</param>
/// <param name="CreatedAtUtc">When it was made.</param>
public sealed record ChannelCategoryRecord(Guid CategoryId, string Name, int Position, DateTime CreatedAtUtc);

/// <summary>Where a channel sits.</summary>
public sealed record ChannelPlacement(Guid ChannelId, Guid? CategoryId, int Position);

/// <summary>Where a category sits.</summary>
public sealed record CategoryPlacement(Guid CategoryId, int Position);

/// <summary>The arrangement as one member sees it.</summary>
/// <param name="Categories">Every category, in order.</param>
/// <param name="Channels">Where each channel they can see sits, in the order they are shown.</param>
public sealed record ChannelLayout(IReadOnlyList<ChannelCategoryRecord> Categories, IReadOnlyList<ChannelPlacement> Channels);

/// <summary>Persistence for categories and for where channels sit (schema migration 5).</summary>
public interface IChannelLayoutStore
{
    Task<IReadOnlyList<ChannelCategoryRecord>> ListCategoriesAsync(CancellationToken cancellationToken);

    Task InsertCategoryAsync(ChannelCategoryRecord category, CancellationToken cancellationToken);

    /// <summary>Renames a category. Returns whether there was one.</summary>
    Task<bool> RenameCategoryAsync(Guid categoryId, string name, CancellationToken cancellationToken);

    /// <summary>Removes a category, leaving its channels in none, all in one transaction. Returns whether there was one.</summary>
    Task<bool> DeleteCategoryAsync(Guid categoryId, CancellationToken cancellationToken);

    /// <summary>
    /// Moves channels and categories, all of it or none. A channel or category no longer there is skipped; a
    /// channel put in a category that is gone ends up in none.
    /// </summary>
    Task ArrangeAsync(
        IReadOnlyList<ChannelPlacement> channels, IReadOnlyList<CategoryPlacement> categories,
        CancellationToken cancellationToken);
}

/// <param name="ChannelId">The channel.</param>
/// <param name="Topic">What it is about; empty or null clears it.</param>
public record SetChannelTopicRequest(Guid ChannelId, string? Topic);

/// <param name="Channels">The channels to move.</param>
/// <param name="Categories">The categories to move.</param>
public record ArrangeChannelsRequest(IReadOnlyList<ChannelPlacement> Channels, IReadOnlyList<CategoryPlacement> Categories);

/// <summary>
/// How a server's channels are laid out: their order, the categories they are grouped in, and each one's
/// topic. All of it is the server's to see, like channel names. Changing any of it needs
/// <see cref="Permission.RenameChannels"/>; there is no permission of its own.
/// </summary>
public sealed class ChannelLayoutService
{
    /// <summary>A channel's topic changed. Data: <see cref="ChannelSummary"/>, per recipient.</summary>
    public const string ChannelUpdated = "channel.updated";

    /// <summary>The arrangement changed. Data: <see cref="ChannelLayout"/>, per recipient.</summary>
    public const string LayoutUpdated = "channel.layout";

    public const int MaximumTopicLength = 1024;
    public const int MaximumCategoryNameLength = 64;
    public const int MaximumCategories = 50;
    public const int MaximumPlacements = 500;
    public const int MaximumPosition = 100_000;

    private readonly ChannelService _channels;
    private readonly IChannelStore _store;
    private readonly IChannelLayoutStore _layout;
    private readonly IPermissionResolver _permissions;
    private readonly IEventPublisher _events;
    private readonly TimeProvider _time;

    public ChannelLayoutService(
        ChannelService channels,
        IChannelStore store,
        IChannelLayoutStore layout,
        IPermissionResolver permissions,
        IEventPublisher events,
        TimeProvider? time = null)
    {
        _channels = channels;
        _store = store;
        _layout = layout;
        _permissions = permissions;
        _events = events;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Sets or clears a channel's topic.</summary>
    public async Task<ChannelSummary> SetTopicAsync(
        UserSession session, SetChannelTopicRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, null, cancellationToken);
        access.Permissions.Require(Permission.RenameChannels, "change this channel's topic");

        var topic = CleanTopic(request.Topic);
        // Read again just before writing, so that a move made meanwhile is what goes out with the event.
        var current = await _store.FindByIdAsync(access.Channel.ChannelId, cancellationToken) ?? access.Channel;
        var updated = current with { Topic = topic };
        await _store.UpdateAsync(updated, cancellationToken);
        await _channels.PublishChannelAsync(ChannelUpdated, updated);

        return ChannelService.ToSummary(updated, access.Permissions);
    }

    /// <summary>Adds a category after the last one.</summary>
    public async Task<ChannelCategoryRecord> CreateCategoryAsync(
        UserSession session, string? name, CancellationToken cancellationToken)
    {
        await RequireArrangingAsync(session, cancellationToken);
        var clean = CleanCategoryName(name);

        var categories = await _layout.ListCategoriesAsync(cancellationToken);
        if (categories.Count >= MaximumCategories)
            throw ApiException.Conflict("too_many_categories",
                $"A server can have at most {MaximumCategories} categories.");

        var category = new ChannelCategoryRecord(Guid.NewGuid(), clean,
            Math.Min(categories.Select(c => c.Position).DefaultIfEmpty(-1).Max() + 1, MaximumPosition),
            _time.GetUtcNow().UtcDateTime);
        await _layout.InsertCategoryAsync(category, cancellationToken);
        await PublishLayoutAsync(cancellationToken);
        return category;
    }

    /// <summary>Renames a category.</summary>
    public async Task<ChannelCategoryRecord> RenameCategoryAsync(
        UserSession session, Guid categoryId, string? name, CancellationToken cancellationToken)
    {
        await RequireArrangingAsync(session, cancellationToken);
        var clean = CleanCategoryName(name);

        if (!await _layout.RenameCategoryAsync(categoryId, clean, cancellationToken))
            throw CategoryNotFound(categoryId);

        await PublishLayoutAsync(cancellationToken);
        return (await _layout.ListCategoriesAsync(cancellationToken)).FirstOrDefault(c => c.CategoryId == categoryId)
            ?? throw CategoryNotFound(categoryId);
    }

    /// <summary>Removes a category; its channels stay, in none. Returns whether there was one.</summary>
    public async Task<bool> DeleteCategoryAsync(UserSession session, Guid categoryId, CancellationToken cancellationToken)
    {
        await RequireArrangingAsync(session, cancellationToken);

        if (!await _layout.DeleteCategoryAsync(categoryId, cancellationToken))
            return false;

        await PublishLayoutAsync(cancellationToken);
        return true;
    }

    /// <summary>Moves channels and categories. Only what is named moves.</summary>
    public async Task<ChannelLayout> ArrangeAsync(
        UserSession session, ArrangeChannelsRequest request, CancellationToken cancellationToken)
    {
        await RequireArrangingAsync(session, cancellationToken);

        if (request.Channels.Count > MaximumPlacements || request.Categories.Count > MaximumPlacements)
            throw InvalidArrangement($"At most {MaximumPlacements} channels and {MaximumPlacements} categories move at once.");
        if (request.Channels.DistinctBy(p => p.ChannelId).Count() != request.Channels.Count
            || request.Categories.DistinctBy(p => p.CategoryId).Count() != request.Categories.Count)
            throw InvalidArrangement("A channel or category is named twice.");
        if (request.Channels.Select(p => p.Position).Concat(request.Categories.Select(p => p.Position))
            .Any(position => position is < 0 or > MaximumPosition))
            throw InvalidArrangement($"Positions go from 0 to {MaximumPosition}.");

        var categories = (await _layout.ListCategoriesAsync(cancellationToken)).Select(c => c.CategoryId).ToHashSet();
        foreach (var id in request.Categories.Select(p => p.CategoryId)
                     .Concat(request.Channels.Select(p => p.CategoryId).OfType<Guid>()))
        {
            if (!categories.Contains(id))
                throw CategoryNotFound(id);
        }

        // Moving a channel needs being able to see it, as everything about a channel does. A direct channel
        // is its two members' own, and sits in no arrangement.
        foreach (var placement in request.Channels)
        {
            var access = await _channels.ResolveAsync(session.UserId, placement.ChannelId, null, cancellationToken);
            if (access.Channel.IsDirect)
                throw ApiException.BadRequest("invalid_direct", "A direct channel has no place among the server's channels.");
        }

        await _layout.ArrangeAsync(request.Channels, request.Categories, cancellationToken);
        await PublishLayoutAsync(cancellationToken);

        return await LayoutForAsync(session.UserId, cancellationToken)
            ?? new ChannelLayout(await _channels.CategoriesAsync(cancellationToken), []);
    }

    /// <summary>The arrangement as <paramref name="userId"/> sees it.</summary>
    private async Task<ChannelLayout?> LayoutForAsync(Guid userId, CancellationToken cancellationToken)
    {
        var categories = await _channels.CategoriesAsync(cancellationToken);
        var visible = new List<ChannelPlacement>();

        foreach (var channel in ChannelService.Arranged(await _store.ListAsync(cancellationToken), categories))
        {
            if ((await _permissions.GetAsync(userId, channel, cancellationToken)).Allows(Permission.ViewChannel))
                visible.Add(new ChannelPlacement(channel.ChannelId, channel.CategoryId, channel.Position));
        }

        return new ChannelLayout(categories, visible);
    }

    /// <summary>Tells every member the arrangement as they see it. Handlers get the categories alone.</summary>
    private async Task PublishLayoutAsync(CancellationToken cancellationToken) =>
        await _events.PublishPerRecipientAsync(LayoutUpdated,
            new ChannelLayout(await _channels.CategoriesAsync(cancellationToken), []),
            LayoutForAsync);

    private async Task RequireArrangingAsync(UserSession session, CancellationToken cancellationToken) =>
        (await _permissions.GetAsync(session.UserId, null, cancellationToken))
        .Require(Permission.RenameChannels, "arrange this server's channels");

    /// <summary>A topic as it is kept: trimmed, every line break or other control character a space, null for none.</summary>
    internal static string? CleanTopic(string? topic)
    {
        var clean = new string((topic ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length > MaximumTopicLength)
            throw ApiException.BadRequest("topic_too_long", $"A topic may be at most {MaximumTopicLength} characters long.");
        return clean.Length == 0 ? null : clean;
    }

    internal static string CleanCategoryName(string? name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length is 0 or > MaximumCategoryNameLength || clean.Any(char.IsControl))
            throw ApiException.BadRequest("invalid_category_name",
                $"A category name is 1 to {MaximumCategoryNameLength} characters, with no line breaks.");
        return clean;
    }

    private static ApiException InvalidArrangement(string message) =>
        ApiException.BadRequest("invalid_arrangement", message);

    private static ApiException CategoryNotFound(Guid categoryId) =>
        ApiException.NotFound("category_not_found", $"There is no category {categoryId} on this server.");
}
