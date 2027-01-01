using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Waits on this PC (<c>http://127.0.0.1:&lt;free port&gt;/callback</c>) for the browser to come back from the login page.
/// </summary>
public sealed class LoopbackCallback : IDisposable
{
    private const int MaxRequestLineBytes = 4096;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _state;

    /// <param name="state">The value that the browser must bring back, so another page can't hand in its own code.</param>
    public LoopbackCallback(string state)
    {
        _state = state;
        _listener.Start();
        RedirectUri = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/callback";
    }

    public string RedirectUri { get; }

    /// <summary>Returns the one-time code, or <see langword="null"/> when the player refused in the browser.</summary>
    public async Task<string?> WaitAsync(CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = ct.Register(() => answer.TrySetCanceled(ct));
        Task accepting = AcceptAsync(answer, done.Token);
        try
        {
            return await answer.Task.ConfigureAwait(false);
        }
        finally
        {
            done.Cancel();
            await accepting.ConfigureAwait(false);
        }
    }

    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync(TaskCompletionSource<string?> answer, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // Browsers also open connections that they never use, so one connection must not block the next.
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = ServeAsync(client, answer);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            answer.TrySetException(new CommunityException("The launcher could not receive the answer of the browser.", ex));
        }
    }

    private async Task ServeAsync(TcpClient client, TaskCompletionSource<string?> answer)
    {
        using (client)
        {
            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                NetworkStream stream = client.GetStream();
                string[] request = (await ReadRequestLineAsync(stream, timeout.Token).ConfigureAwait(false)).Split(' ');
                bool isAnswer = TryReadAnswer(request, out string? code);
                string text = !isAnswer ? "Nothing to see here."
                    : code is null ? "Login cancelled. You can close this page."
                    : "Logged in. You can close this page and go back to the launcher.";
                byte[] page = Encoding.UTF8.GetBytes(
                    "<!doctype html><meta charset=\"utf-8\"><title>BLRC Launcher</title>" +
                    "<body style=\"background:#0f172a;color:#e2e8f0;font:18px Segoe UI,sans-serif;text-align:center;padding-top:20vh\">" +
                    text);
                byte[] head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {(isAnswer ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                    $"Content-Length: {page.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
                try
                {
                    await stream.WriteAsync(head, timeout.Token).ConfigureAwait(false);
                    await stream.WriteAsync(page, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (isAnswer)
                    {
                        answer.TrySetResult(code);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // The browser closed the connection or never used it.
            }
        }
    }

    private bool TryReadAnswer(string[] request, out string? code)
    {
        code = null;
        if (request.Length != 3 || request[0] != "GET" || !request[1].StartsWith("/callback?", StringComparison.Ordinal))
        {
            return false;
        }

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in request[1]["/callback?".Length..].Split('&'))
        {
            string[] parts = pair.Split('=', 2);
            query[parts[0]] = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty;
        }

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(query.GetValueOrDefault("state", string.Empty)), Encoding.UTF8.GetBytes(_state)))
        {
            return false;
        }

        string received = query.GetValueOrDefault("code", string.Empty);
        code = received.Length > 0 ? received : null;
        return code is not null || query.ContainsKey("error");
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxRequestLineBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
            int end = Array.IndexOf(buffer, (byte)'\r', 0, length);
            if (end >= 0)
            {
                return Encoding.ASCII.GetString(buffer, 0, end);
            }
        }

        return string.Empty;
    }
}
