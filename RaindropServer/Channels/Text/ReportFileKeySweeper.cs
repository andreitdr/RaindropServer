using Microsoft.Extensions.Hosting;

namespace RaindropServer.Channels.Text;

/// <summary>
/// Erases the keys of reported files once their report has been closed for
/// <see cref="MessageReportService.FileRetention"/>. That is also what lets go of the files themselves: while
/// a report holds a file's key the attachment maintenance pass leaves the file alone, and afterwards it
/// removes it if its message is gone. Runs at startup and every <see cref="Interval"/>.
/// </summary>
public sealed class ReportFileKeySweeper : BackgroundService
{
    /// <summary>How often the sweep runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IMessageReportStore _reports;
    private readonly TimeProvider _time;

    public ReportFileKeySweeper(IMessageReportStore reports, TimeProvider? time = null)
    {
        _reports = reports;
        _time = time ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _time);

        try
        {
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The database being briefly unreachable must not take the server down; the next tick
                    // tries again.
                    Console.Error.WriteLine($"[raindrop] erasing the keys of reported files failed: {ex.Message}");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Erases every key whose report was closed long enough ago. Returns how many went.</summary>
    public Task<int> SweepAsync(CancellationToken cancellationToken) =>
        _reports.EraseFileKeysAsync(
            _time.GetUtcNow().UtcDateTime - MessageReportService.FileRetention, cancellationToken);
}
