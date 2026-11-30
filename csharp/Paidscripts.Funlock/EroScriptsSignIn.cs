// EroScripts sign-in with Discourse "User API Keys" (scope session_info only).
// Same flow as the Paidscripts reference player:
//
// 1. Make an RSA key pair and open /user-api-key/new in the user's browser.
// 2. The user clicks Authorize on EroScripts.
// 3. EroScripts sends the browser back to this app (a tiny one-time listener on
//    127.0.0.1) with a payload only this app's RSA key can open: { key, nonce }.
// 4. The app gives that key to paidscripts.fun, which asks EroScripts who it is
//    (/session/current.json) and then forgets the key. The app does not keep it either.
//
// Before this is used for real: the EroScripts owner has to agree, and add
// http://127.0.0.1 to the forum's "allowed user api auth redirects" setting.

using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public static class EroScriptsSignIn
    {
        public const string Forum = "https://discuss.eroscripts.com";
        public const string AppName = "paidscripts.fun";

        /// <summary>Runs steps 1 to 3 and returns the User API Key. openBrowser is given the address to open.</summary>
        public static async Task<string> AuthorizeAsync(string clientId, Action<string> openBrowser, CancellationToken ct, string forum = Forum)
        {
            using var rsa = RSA.Create(2048);
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var redirect = $"http://127.0.0.1:{port}/signed-in";
                string Q(string k, string v) => $"{k}={Uri.EscapeDataString(v)}";
                var url = $"{forum.TrimEnd('/')}/user-api-key/new?" + string.Join("&",
                    Q("application_name", AppName), Q("client_id", clientId), Q("scopes", "session_info"),
                    Q("public_key", rsa.ExportSubjectPublicKeyInfoPem()), Q("nonce", nonce), Q("auth_redirect", redirect));
                openBrowser(url);

                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(ct);
                    using var stream = client.GetStream();
                    var request = await ReadRequestLine(stream, ct);
                    var target = request.Split(' ').Length > 1 ? request.Split(' ')[1] : "";
                    var q = target.IndexOf('?');
                    var path = q >= 0 ? target[..q] : target;
                    if (path != "/signed-in")
                    {
                        await Reply(stream, 404, "Not here.", ct);
                        continue;
                    }
                    string payload = null;
                    foreach (var part in (q >= 0 ? target[(q + 1)..] : "").Split('&'))
                        if (part.StartsWith("payload="))
                            payload = Uri.UnescapeDataString(part["payload=".Length..].Replace('+', ' '));
                    if (payload == null)
                    {
                        await Reply(stream, 400, "EroScripts did not send an answer. Please try signing in again from the Paidscripts Helper.", ct);
                        throw new LockError("EroScripts did not send an answer. Please try again.");
                    }
                    string key;
                    try
                    {
                        var raw = rsa.Decrypt(Convert.FromBase64String(payload.Replace(' ', '+')), RSAEncryptionPadding.Pkcs1);
                        using var doc = JsonDocument.Parse(raw);
                        if (doc.RootElement.GetProperty("nonce").GetString() != nonce)
                            throw new LockError("The answer from EroScripts was for a different sign-in.");
                        key = doc.RootElement.GetProperty("key").GetString();
                    }
                    catch (Exception e) when (e is not LockError)
                    {
                        await Reply(stream, 400, "The answer from EroScripts could not be read. Please try again.", ct);
                        throw new LockError("The answer from EroScripts could not be read.");
                    }
                    await Reply(stream, 200, "You are signed in. You can close this tab and go back to the Paidscripts Helper.", ct);
                    return key;
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        static async Task<string> ReadRequestLine(NetworkStream s, CancellationToken ct)
        {
            var buf = new byte[16384];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n") && sb.Length < 16384)
            {
                var n = await s.ReadAsync(buf, ct);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
            var text = sb.ToString();
            var end = text.IndexOf("\r\n", StringComparison.Ordinal);
            return end >= 0 ? text[..end] : text;
        }

        static async Task Reply(NetworkStream s, int status, string message, CancellationToken ct)
        {
            var html = "<!doctype html><meta charset=utf-8><title>Paidscripts</title>"
                + "<body style=\"font-family:sans-serif;background:#16161d;color:#eee;display:grid;place-items:center;height:90vh\">"
                + $"<p style=\"font-size:20px\">{WebUtility.HtmlEncode(message)}</p></body>";
            var body = Encoding.UTF8.GetBytes(html);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await s.WriteAsync(head, ct);
            await s.WriteAsync(body, ct);
        }
    }
}
