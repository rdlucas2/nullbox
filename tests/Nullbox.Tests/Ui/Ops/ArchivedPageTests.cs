using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Nullbox.Core.Gmail;
using Nullbox.Core.Pipeline;
using Nullbox.Core.Rules;
using ArchivedPage = Nullbox.Web.Components.Pages.Archived;

namespace Nullbox.Tests.Ui.Ops;

public sealed class ArchivedPageTests : OpsPageTest
{
    private const string PromoAnswers = """
        {"category":{"type":"choice","choice":"promo","confidence":0.998},"from_a_person":{"type":"noul","noul":0.02}}
        """;

    private static readonly DateTimeOffset Nov27 = new(2026, 11, 27, 14, 5, 0, TimeSpan.Zero);

    public ArchivedPageTests()
    {
        Ctx.Services.AddTransient<IDecisionLog>(_ => Db.Log());
        Ctx.Services.AddSingleton<IGmailService>(Gmail);
    }

    private static DecisionRecord Record(
        string messageId, DecisionOutcome outcome, string from, string subject, string[] decisions, params string[] actions) => new(
            messageId,
            "promo-cleanup@v1",
            outcome is DecisionOutcome.DryRun ? RuleSetMode.DryRun : RuleSetMode.Live,
            outcome,
            decisions,
            actions,
            [],
            "jev",
            PromoAnswers,
            Nov27)
        {
            StateJson = JsonSerializer.Serialize(new { from, subject }),
            Labels = [GmailLabels.Inbox, GmailLabels.Unread],
        };

    private static DecisionRecord Archived(string messageId, DecisionOutcome outcome = DecisionOutcome.Applied, string from = "Vrbo <mail@eg.vrbo.com>", string subject = "Book Hawaii")
        => Record(messageId, outcome, from, subject, ["Archive confident promos"], "label:nullbox/promo", "mark_read", "archive");

    private async Task<long> IdOf(string messageId, DecisionOutcome outcome = DecisionOutcome.Applied)
        => (await Db.Log().ListAsync(messageId)).Single(r => r.Outcome == outcome).Id;

    private IRenderedComponent<ArchivedPage> Search(string text)
    {
        var cut = Ctx.Render<ArchivedPage>();
        cut.Find("[data-testid=archived-search]").Change(text);
        cut.Find("[data-testid=archived-search-go]").Click();
        return cut;
    }

    [Fact]
    public async Task The_list_shows_only_mail_taken_out_of_the_inbox_with_sender_subject_rule_reasons_and_a_gmail_link()
    {
        await Db.Log().RecordAsync(Archived("m1"));
        await Db.Log().RecordAsync(Record("protected", DecisionOutcome.Applied, "Steam <noreply@steampowered.com>", "Sale", ["Archive confident promos"], "label:nullbox/promo"));
        await Db.Log().RecordAsync(Archived("trial", DecisionOutcome.DryRun));
        await Db.Log().RecordAsync(Record("kept", DecisionOutcome.NoChange, "A Person <a@example.com>", "Hi", ["Never touch mail from real people"]));
        await Db.Log().RecordAsync(Record("trashed", DecisionOutcome.Applied, "Spam Co <x@spam.example>", "Win", ["Delete junk"], "delete"));
        var m1 = await IdOf("m1");
        var trashed = await IdOf("trashed");

        var cut = Ctx.Render<ArchivedPage>();

        var rows = cut.FindAll("[data-testid^=archived-row-]");
        Assert.Equal([$"archived-row-{trashed}", $"archived-row-{m1}"], rows.Select(r => r.GetAttribute("data-testid")));
        var row = rows[1].TextContent;
        Assert.Contains("Vrbo", row, StringComparison.Ordinal);
        Assert.Contains("Book Hawaii", row, StringComparison.Ordinal);
        Assert.Contains("Archive confident promos", row, StringComparison.Ordinal);
        Assert.Contains("category: promo 1.00", row, StringComparison.Ordinal);
        Assert.Contains("from_a_person: 0.02", row, StringComparison.Ordinal);
        Assert.Equal("https://mail.google.com/mail/u/0/#all/m1", cut.Find($"[data-testid=archived-link-{m1}]").GetAttribute("href"));
        Assert.Equal("https://mail.google.com/mail/u/0/#trash/trashed", cut.Find($"[data-testid=archived-link-{trashed}]").GetAttribute("href"));
        Assert.Contains("Trash", rows[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Including_dry_runs_adds_what_a_trial_rule_set_would_have_archived_without_an_undo()
    {
        await Db.Log().RecordAsync(Archived("trial", DecisionOutcome.DryRun));
        await Db.Log().RecordAsync(Archived("m1"));
        var trial = await IdOf("trial", DecisionOutcome.DryRun);
        var cut = Ctx.Render<ArchivedPage>();
        Assert.Single(cut.FindAll("[data-testid^=archived-row-]"));

        cut.Find("[data-testid=include-dry-runs]").Change(true);

        Assert.Equal(2, cut.FindAll("[data-testid^=archived-row-]").Count);
        Assert.Contains("Dry run", cut.Find($"[data-testid=archived-row-{trial}]").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll($"[data-testid=undo-{trial}]"));
    }

    [Fact]
    public async Task An_open_undo_stays_with_its_message_when_the_list_changes()
    {
        await Db.Log().RecordAsync(Archived("m1"));
        var m1 = await IdOf("m1");
        await Db.Log().RecordAsync(Archived("trial", DecisionOutcome.DryRun)); // newer, so it lands above m1 once dry runs show
        var cut = Ctx.Render<ArchivedPage>();
        cut.Find($"[data-testid=undo-{m1}]").Click();

        cut.Find("[data-testid=include-dry-runs]").Change(true);

        Assert.NotNull(cut.Find($"[data-testid=confirm-undo-{m1}]"));
        Assert.Single(cut.FindAll("[data-testid^=confirm-undo-]"), e => e.GetAttribute("data-testid") == $"confirm-undo-{m1}");
    }

    [Fact]
    public async Task Rows_are_grouped_by_day_newest_first()
    {
        await Db.Log().RecordAsync(Archived("older") with { At = Nov27.AddDays(-1) });
        await Db.Log().RecordAsync(Archived("newer"));

        var cut = Ctx.Render<ArchivedPage>();

        Assert.Equal(
            ["Friday, November 27, 2026", "Thursday, November 26, 2026"],
            cut.FindAll("[data-testid=archived-day]").Select(d => d.TextContent.Trim()));
    }

    [Fact]
    public async Task Load_older_brings_the_next_page()
    {
        for (var i = 0; i < 51; i++)
        {
            await Db.Log().RecordAsync(Archived($"m{i}"));
        }

        var cut = Ctx.Render<ArchivedPage>();
        Assert.Equal(50, cut.FindAll("[data-testid^=archived-row-]").Count);

        cut.Find("[data-testid=archived-more]").Click();

        Assert.Equal(51, cut.FindAll("[data-testid^=archived-row-]").Count);
        Assert.Empty(cut.FindAll("[data-testid=archived-more]"));
    }

    [Fact]
    public async Task Undo_puts_the_message_back_only_after_confirming_and_is_logged()
    {
        await Db.Log().RecordAsync(Archived("m1"));
        var id = await IdOf("m1");
        var cut = Ctx.Render<ArchivedPage>();

        cut.Find($"[data-testid=undo-{id}]").Click();
        Assert.Empty(Gmail.Changes);
        cut.Find($"[data-testid=confirm-undo-{id}-yes]").Click();

        cut.WaitForElement($"[data-testid=undo-done-{id}]");
        Assert.Equal(["label:nullbox/promo", "modify:m1:+UNREAD,INBOX:-Label_nullbox/promo"], Gmail.Changes);
        Assert.Single(await Db.Log().ListAsync("m1"), r => r.Outcome == DecisionOutcome.Undone);
    }

    [Fact]
    public async Task Mail_already_put_back_says_so_instead_of_offering_undo()
    {
        await Db.Log().RecordAsync(Archived("m1"));
        var archived = (await Db.Log().ListAsync("m1")).Single();
        await Db.Log().RecordAsync(DecisionUndo.UndoneRecord(archived, ["Move it back to the inbox"], Nov27.AddHours(1)));

        var cut = Ctx.Render<ArchivedPage>();

        Assert.Single(cut.FindAll("[data-testid^=archived-row-]"));
        Assert.Contains("Put back", cut.Find($"[data-testid=undone-{archived.Id}]").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll($"[data-testid=undo-{archived.Id}]"));
    }

    [Fact]
    public async Task Searching_finds_mail_left_in_the_inbox_once_per_message_and_says_why()
    {
        const string teacher = "\"Kacsur, Mackenzie L\" <kacsurml@svsd.net>";
        await Db.Log().RecordAsync(Record("t1", DecisionOutcome.NoChange, teacher, "Fw: Upcoming evaluation", ["Never touch mail from real people"]));
        await Db.Log().RecordAsync(Record("t1", DecisionOutcome.NoChange, teacher, "Fw: Upcoming evaluation", []) with { RuleSetKey = "important-mail-guard@v1" });
        await Db.Log().RecordAsync(Archived("m1"));

        var cut = Search("kacsur");

        var found = Assert.Single(cut.FindAll("[data-testid^=found-]"));
        Assert.Equal("found-t1", found.GetAttribute("data-testid"));
        Assert.Contains("Kacsur, Mackenzie L", found.TextContent, StringComparison.Ordinal);
        Assert.Contains("Left in inbox", found.TextContent, StringComparison.Ordinal);
        Assert.Contains("Never touch mail from real people", found.TextContent, StringComparison.Ordinal);
        Assert.Equal("https://mail.google.com/mail/u/0/#all/t1", found.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(cut.FindAll("[data-testid^=archived-row-]"));
    }

    [Fact]
    public async Task Searching_finds_archived_mail_with_the_rule_that_archived_it_and_an_undo()
    {
        await Db.Log().RecordAsync(Archived("m1"));
        var id = await IdOf("m1");

        var cut = Search("VRBO");

        var found = cut.Find("[data-testid=found-m1]");
        Assert.Contains("Archived by Archive confident promos", found.TextContent, StringComparison.Ordinal);
        Assert.NotNull(found.QuerySelector($"[data-testid=undo-{id}]"));
    }

    [Fact]
    public async Task Searching_shows_when_only_a_dry_run_would_have_archived_it()
    {
        await Db.Log().RecordAsync(Archived("trial", DecisionOutcome.DryRun, from: "Squarespace <noreply@squarespace.com>", subject: "55% off"));

        var cut = Search("squarespace");

        var found = cut.Find("[data-testid=found-trial]").TextContent;
        Assert.Contains("Left in inbox", found, StringComparison.Ordinal);
        Assert.Contains("dry run would have archived it", found, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_with_no_match_says_where_else_to_look_and_clearing_it_goes_back_to_the_list()
    {
        await Db.Log().RecordAsync(Archived("m1"));

        var cut = Search("nobody");

        Assert.Contains("spam", cut.Find("[data-testid=found-empty]").TextContent, StringComparison.OrdinalIgnoreCase);
        cut.Find("[data-testid=archived-search-clear]").Click();
        Assert.Single(cut.FindAll("[data-testid^=archived-row-]"));
        Assert.Empty(cut.FindAll("[data-testid=found-empty]"));
    }
}
