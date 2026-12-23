using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Approov.Util.Sig;
using Xunit;

namespace Approov.Tests;

/// <summary>
/// Compares the header value that is signed with the bytes a socket server receives.
/// </summary>
public class SignedHeaderWireTests
{
    public static TheoryData<string, string[], string> Headers => new()
    {
        // the products of a User-Agent are separated by a space, not by a comma
        { "User-Agent", new[] { "App/1.0 (iOS 18) Extra/2" }, "App/1.0 (iOS 18) Extra/2" },
        { "User-Agent", new[] { "App/1.0", "(iOS 18)", "Extra/2" }, "App/1.0 (iOS 18) Extra/2" },
        { "X-Several", new[] { "one", "two", "three" }, "one, two, three" },
        { "Accept", new[] { "text/plain", "text/html" }, "text/plain, text/html" },
        { "Accept", new[] { "text/plain,text/html" }, "text/plain, text/html" },
        // RFC 9421 section 2.1: only the whitespace at the start and at the end is removed
        { "X-Padded", new[] { " \t one  two\t " }, "one  two" },
        { "X-Single", new[] { "a, b" }, "a, b" },
        { "X-Empty", new[] { "" }, "" },
        { "Content-Type", new[] { "application/json;charset=utf-8" }, "application/json; charset=utf-8" },
    };

    [Theory]
    [MemberData(nameof(Headers))]
    public async Task SignedValue_IsTheValueTheServerReceives(
        string name, string[] values, string expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/")
        {
            Content = new ByteArrayContent(new byte[] { 1 })
        };
        if (name == "Content-Type")
            Assert.True(request.Content.Headers.TryAddWithoutValidation(name, values));
        else
            Assert.True(request.Headers.TryAddWithoutValidation(name, values));

        string signed = new ApproovHttpMessageComponentProvider(request)
            .GetComponentValue(name.ToLowerInvariant());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<string> head = ReceiveHeadAsync(listener, timeout.Token);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var response = await client.SendAsync(request, timeout.Token);

        string line = Assert.Single((await head).Split("\r\n"),
            l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expected, line[(name.Length + 1)..].Trim(' ', '\t'));
        Assert.Equal(expected, signed);
    }

    // Accepts one connection, reads the request line and the headers, and answers 200.
    private static async Task<string> ReceiveHeadAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        var stream = connection.GetStream();
        var received = new StringBuilder();
        var buffer = new byte[4096];
        int end;
        while ((end = received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
        {
            int count = await stream.ReadAsync(buffer, token);
            if (count == 0) throw new IOException("The connection closed before the headers ended");
            received.Append(Encoding.Latin1.GetString(buffer, 0, count));
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
        return received.ToString(0, end);
    }
}
