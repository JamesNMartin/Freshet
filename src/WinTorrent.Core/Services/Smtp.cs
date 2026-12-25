using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using WinTorrent.Network;

namespace WinTorrent.Core.Services;

/// <summary>Sends one plain-text message over the torrent network. Credentials are never sent without TLS.</summary>
static class Smtp
{
    public static async Task SendAsync(ITorrentNetwork network, AppSettings s, string subject, string body, CancellationToken token)
    {
        foreach (var value in (string[])[s.MailFrom, s.MailTo])
        {
            if (value.Length == 0 || value.AsSpan().IndexOfAny('\r', '\n', '<') >= 0)
                throw new ArgumentException("Enter valid sender and recipient addresses.");
        }
        Stream stream = await network.ConnectHostAsync(s.MailServer, s.MailPort, AddressFamily.Unspecified, token).ConfigureAwait(false);
        try
        {
            var secure = false;
            async Task UpgradeAsync()
            {
                var tls = new SslStream(stream);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = s.MailServer }, token).ConfigureAwait(false);
                secure = true;
            }

            if (s.MailTls && s.MailPort == 465)
                await UpgradeAsync().ConfigureAwait(false);
            await ExpectAsync('2').ConfigureAwait(false);
            var greeting = await CommandAsync("EHLO localhost", '2').ConfigureAwait(false);
            if (s.MailTls && !secure)
            {
                if (!greeting.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The mail server does not offer a secure connection.");
                await CommandAsync("STARTTLS", '2').ConfigureAwait(false);
                await UpgradeAsync().ConfigureAwait(false);
                await CommandAsync("EHLO localhost", '2').ConfigureAwait(false);
            }
            if (s.MailUser.Length > 0)
            {
                if (!secure)
                    throw new IOException("Signing in to the mail server needs a secure connection.");
                await CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{s.MailUser}\0{s.MailPassword}")), '2').ConfigureAwait(false);
            }
            await CommandAsync($"MAIL FROM:<{s.MailFrom}>", '2').ConfigureAwait(false);
            await CommandAsync($"RCPT TO:<{s.MailTo}>", '2').ConfigureAwait(false);
            await CommandAsync("DATA", '3').ConfigureAwait(false);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body), Base64FormattingOptions.InsertLineBreaks);
            await CommandAsync($"From: <{s.MailFrom}>\r\nTo: <{s.MailTo}>\r\nDate: {DateTimeOffset.UtcNow:r}\r\nMessage-ID: <{Guid.NewGuid():N}@localhost>\r\n"
                + $"Subject: =?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(subject))}?=\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n"
                + $"Content-Transfer-Encoding: base64\r\n\r\n{encoded}\r\n.", '2').ConfigureAwait(false);
            await stream.WriteAsync("QUIT\r\n"u8.ToArray(), token).ConfigureAwait(false);
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        async Task<string> CommandAsync(string command, char expected)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(command + "\r\n"), token).ConfigureAwait(false);
            return await ExpectAsync(expected).ConfigureAwait(false);
        }

        async Task<string> ExpectAsync(char expected)
        {
            var all = new StringBuilder();
            while (true)
            {
                var line = new List<byte>();
                var one = new byte[1];
                do
                {
                    await stream.ReadExactlyAsync(one, token).ConfigureAwait(false);
                    line.Add(one[0]);
                }
                while (one[0] != '\n' && line.Count < 4096);
                var text = Encoding.UTF8.GetString([.. line]).TrimEnd();
                all.AppendLine(text);
                if (text.Length >= 4 && text[3] == '-' && all.Length < 65536)
                    continue;
                return text.Length > 0 && text[0] == expected ? all.ToString() : throw new IOException($"The mail server answered: {text}");
            }
        }
    }
}
