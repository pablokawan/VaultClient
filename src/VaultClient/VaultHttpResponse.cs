namespace Vault;

internal static class VaultHttpResponse
{
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request,
        int maxResponseBytes, CancellationToken cancellationToken)
    {
        // ResponseHeadersRead avoids buffering an unbounded body. Keep the configured
        // HTTP timeout in effect until the body has been completely downloaded.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        try
        {
            if (response.IsSuccessStatusCode)
                await BufferContentAsync(response, Math.Min(maxResponseBytes, http.MaxResponseContentBufferSize),
                    timeout.Token).ConfigureAwait(false);
            return response;
        }
        catch (IOException)
        {
            response.Dispose();
            throw new HttpRequestException("Vault response is unavailable.");
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task BufferContentAsync(HttpResponseMessage response, long maxResponseBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxResponseBytes)
            throw new HttpRequestException("Vault response exceeded the configured size limit.");

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (read > maxResponseBytes - buffer.Length)
                    throw new HttpRequestException("Vault response exceeded the configured size limit.");
                buffer.Write(chunk, 0, read);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        response.Content.Dispose();
        response.Content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
