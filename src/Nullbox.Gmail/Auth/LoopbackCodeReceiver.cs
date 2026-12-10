using Google.Apis.Auth.OAuth2;

namespace Nullbox.Gmail.Auth;

/// <summary>
/// Google's loopback-redirect receiver for nullbox-auth, for machines that can't open a browser (WSL without wslu, SSH,
/// containers). <see cref="LocalServerCodeReceiver"/> gives up when it can't open one; this prints the consent URL
/// instead and keeps listening, so the sign-in can be finished in any browser that reaches this machine's localhost.
/// </summary>
/// <param name="output">Where to print the URL when no browser opens.</param>
/// <param name="openBrowser">Opens a URL and says whether it worked; defaults to Google's own launcher.</param>
public sealed class LoopbackCodeReceiver(TextWriter output, Func<string, bool>? openBrowser = null) : LocalServerCodeReceiver
{
    protected override bool OpenBrowser(string url)
    {
        bool opened;
        try
        {
            opened = openBrowser is null ? base.OpenBrowser(url) : openBrowser(url);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            opened = false;
        }

        if (!opened)
        {
            output.WriteLine("Couldn't open a browser. Open this URL in a browser on this machine and approve:");
            output.WriteLine();
            output.WriteLine(url);
            output.WriteLine();
            output.WriteLine("Waiting for Google to send you back here...");
        }

        // Always true: the receiver keeps listening for the redirect either way.
        return true;
    }
}
