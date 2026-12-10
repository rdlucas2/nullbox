namespace Nullbox.Web.Components.Ops;

/// <summary>Links that open Gmail in the browser, in the first signed-in Google account.</summary>
public static class GmailLinks
{
    private const string Base = "https://mail.google.com/mail/u/0/";

    /// <summary>
    /// Opens one message by its Gmail API id: from All Mail, or from Trash when <paramref name="inTrash"/> (All Mail
    /// leaves Trash out).
    /// </summary>
    public static string Message(string messageId, bool inTrash = false)
        => $"{Base}#{(inTrash ? "trash" : "all")}/{Uri.EscapeDataString(messageId)}";
}
