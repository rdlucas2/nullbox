using System.ComponentModel;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Nullbox.Gmail.Auth;

namespace Nullbox.Tests.Gmail.Auth;

public sealed class LoopbackCodeReceiverTests
{
    private static AuthorizationCodeRequestUrl ConsentRequest(LoopbackCodeReceiver receiver) => new(new Uri("https://accounts.google.com/o/oauth2/v2/auth"))
    {
        ClientId = "test-client",
        RedirectUri = receiver.RedirectUri,
        Scope = "https://www.googleapis.com/auth/gmail.modify",
    };

    /// <summary>Plays Google's redirect back to the receiver once it is listening, and returns what it received.</summary>
    private static async Task<AuthorizationCodeResponseUrl> RedirectAsync(LoopbackCodeReceiver receiver, Task<AuthorizationCodeResponseUrl> receiving)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.GetAsync(new Uri($"{receiver.RedirectUri}?code=the-code"));
        return await receiving.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<string> WaitForOutputAsync(StringWriter output)
    {
        for (var i = 0; i < 100 && !output.ToString().Contains("test-client", StringComparison.Ordinal); i++)
        {
            await Task.Delay(50);
        }

        return output.ToString();
    }

    [Fact]
    public async Task Without_a_browser_it_prints_the_consent_url_and_still_takes_the_redirect()
    {
        var output = new StringWriter();
        var receiver = new LoopbackCodeReceiver(TextWriter.Synchronized(output), _ => throw new Win32Exception(2, "No such file or directory: xdg-open"));
        var request = ConsentRequest(receiver);

        var receiving = receiver.ReceiveCodeAsync(request, CancellationToken.None);
        var printed = await WaitForOutputAsync(output);

        Assert.Contains("https://accounts.google.com/o/oauth2/v2/auth?", printed, StringComparison.Ordinal);
        Assert.Contains("client_id=test-client", printed, StringComparison.Ordinal);
        Assert.Equal("the-code", (await RedirectAsync(receiver, receiving)).Code);
    }

    [Fact]
    public async Task A_browser_that_reports_it_could_not_open_also_gets_the_url_printed()
    {
        var output = new StringWriter();
        var receiver = new LoopbackCodeReceiver(TextWriter.Synchronized(output), _ => false);

        var receiving = receiver.ReceiveCodeAsync(ConsentRequest(receiver), CancellationToken.None);

        Assert.Contains("client_id=test-client", await WaitForOutputAsync(output), StringComparison.Ordinal);
        Assert.Equal("the-code", (await RedirectAsync(receiver, receiving)).Code);
    }

    [Fact]
    public async Task When_the_browser_opens_it_gets_the_consent_url_and_nothing_is_printed()
    {
        var output = new StringWriter();
        string? opened = null;
        var receiver = new LoopbackCodeReceiver(TextWriter.Synchronized(output), url =>
        {
            opened = url;
            return true;
        });

        var received = await RedirectAsync(receiver, receiver.ReceiveCodeAsync(ConsentRequest(receiver), CancellationToken.None));

        Assert.Equal("the-code", received.Code);
        Assert.Contains("client_id=test-client", opened, StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }
}
