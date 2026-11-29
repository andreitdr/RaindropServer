using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace PushGateway;

/// <summary>
/// The little JSON Web Token writing both providers need. Hand-written, like the server's LiveKit
/// tokens: two fixed shapes do not justify a JWT library.
/// </summary>
internal static class Jwt
{
    /// <summary>Writes <c>base64url(header).base64url(claims).base64url(signature)</c>.</summary>
    public static string Sign(Action<Utf8JsonWriter> header, Action<Utf8JsonWriter> claims, Func<byte[], byte[]> sign)
    {
        var signingInput = $"{Base64Url.EncodeToString(Json(header))}.{Base64Url.EncodeToString(Json(claims))}";
        var signature = sign(Encoding.ASCII.GetBytes(signingInput));
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>One JSON object, written by <paramref name="write"/> between its braces.</summary>
    public static byte[] Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
