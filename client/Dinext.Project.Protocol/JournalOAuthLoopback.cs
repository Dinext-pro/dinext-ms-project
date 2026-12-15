using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

/// <summary>Receives the one browser return on the registered local address.</summary>
public sealed class JournalOAuthLoopback : IDisposable
{
    private static readonly Uri Callback = new(JournalOAuthClient.CallbackAddress);
    private readonly JournalOAuthAttempt _attempt;
    private readonly TcpListener _listener = new(IPAddress.Loopback, Callback.Port);

    public JournalOAuthLoopback(JournalOAuthAttempt attempt)
    {
        _attempt = attempt ?? throw new ArgumentNullException(nameof(attempt));
        _listener.Server.ExclusiveAddressUse = true;
        try
        {
            _listener.Start(backlog: 4);
        }
        catch
        {
            _listener.Stop();
            throw;
        }
    }

    public async Task<Uri> ReceiveAsync(CancellationToken token)
    {
        using var stopListening = token.Register(_listener.Stop);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var browser = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                var callback = await ReadBrowserReturnAsync(browser, token).ConfigureAwait(false);
                if (callback is not null)
                    return callback;
            }
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            (error is SocketException || error is ObjectDisposedException || error is InvalidOperationException))
        {
            throw new OperationCanceledException(token);
        }
    }

    private async Task<Uri?> ReadBrowserReturnAsync(TcpClient browser, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var endRequest = timeout.Token.Register(browser.Close);
        Uri? accepted = null;
        try
        {
            using var stream = browser.GetStream();
            var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
            var declined = request is not null && _attempt.IsAccessDenied(request);
            if (request is not null && (declined || _attempt.TryReadCode(request, out _)))
                accepted = request;
            var status = accepted is not null ? "200 OK" : "400 Bad Request";
            var message = accepted is not null ? "Ответ получен. Вернитесь в Microsoft Project."
                : "Ответ входа недействителен. Вернитесь в окно входа Microsoft Project.";
            if (declined)
                message = "Вход в Dinext отменён. Вернитесь в Microsoft Project.";
            var body = Encoding.UTF8.GetBytes(message);
            var length = body.Length.ToString(CultureInfo.InvariantCulture);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {length}\r\n" +
                "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\n" +
                "Referrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, 0, headers.Length, timeout.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException || error is ObjectDisposedException ||
            (error is OperationCanceledException && timeout.IsCancellationRequested))
        {
            token.ThrowIfCancellationRequested();
        }
        return accepted;
    }

    private static async Task<Uri?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var bytes = new byte[8192];
        for (var offset = 0; offset < bytes.Length;)
        {
            var length = await stream.ReadAsync(bytes, offset, bytes.Length - offset, token).ConfigureAwait(false);
            if (length == 0)
                return null;
            offset += length;
            var text = Encoding.ASCII.GetString(bytes, 0, offset);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
                return ParseRequest(text.Substring(0, end));
        }
        return null;
    }

    private static Uri? ParseRequest(string request)
    {
        var lines = request.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var start = lines[0].Split(' ');
        if (start.Length != 3 || start[0] != "GET" ||
            (start[2] != "HTTP/1.1" && start[2] != "HTTP/1.0") ||
            !start[1].StartsWith(Callback.AbsolutePath + "?", StringComparison.Ordinal))
        {
            return null;
        }

        var host = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (host.Length != 1 || host[0].Substring(5).Trim() != Callback.Authority)
            return null;
        return Uri.TryCreate(Callback.GetLeftPart(UriPartial.Authority) + start[1], UriKind.Absolute, out var uri) ? uri : null;
    }

    public void Dispose() => _listener.Stop();
}
