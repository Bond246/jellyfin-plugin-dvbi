using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.DvbI.Http;

/// <summary>
/// Reads text responses up to a size limit, so a misbehaving server cannot exhaust memory. The request has to
/// be sent with <see cref="HttpCompletionOption.ResponseHeadersRead"/>; otherwise .NET has already buffered
/// the whole body.
/// </summary>
internal static class LimitedContentReader
{
    /// <summary>
    /// Time limit for a body: with <see cref="HttpCompletionOption.ResponseHeadersRead"/> the timeout of the
    /// HTTP client only covers the headers.
    /// </summary>
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Reads the response body as text.
    /// </summary>
    /// <param name="content">Response content.</param>
    /// <param name="maxBytes">Size limit in bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The body.</returns>
    /// <exception cref="HttpRequestException">The body is too large or the connection broke.</exception>
    public static async Task<string> ReadAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BodyTimeout);
        try
        {
            var stream = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > maxBytes)
                    {
                        throw TooLarge(maxBytes);
                    }

                    await buffer.WriteAsync(chunk.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }

                buffer.Position = 0;
                using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (IOException ex)
        {
            throw new HttpRequestException("The connection broke while reading the response", ex);
        }
    }

    private static HttpRequestException TooLarge(long maxBytes)
        => new("The document is larger than " + maxBytes + " bytes");
}
