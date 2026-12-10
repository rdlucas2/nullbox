using Bunit;
using Nullbox.Core.Backlog;
using Nullbox.Core.Rules;
using Nullbox.Tests.Backlog;
using Nullbox.Web.Components.Ops;

namespace Nullbox.Tests.Ui.Ops;

public sealed class BacklogPanelTests : OpsPageTest
{
    private readonly RecordingJobClient _jobs = new();

    public BacklogPanelTests() => Ctx.Services.AddBacklogServices(Db, Gmail, _jobs);

    private async Task SeedRuleSetsAsync()
    {
        await Db.ActivateAsync(RuleSetSeeds.Load(RuleSetSeeds.PromoCleanup) with { Mode = RuleSetMode.Live });
        await Db.ActivateAsync(RuleSetSeeds.Load(RuleSetSeeds.ImportantMailGuard) with { Mode = RuleSetMode.DryRun });
        Gmail.Search = _ => ["n3", "n2", "n1"];
    }

    private IRenderedComponent<BacklogPanel> Render() => Ctx.Render<BacklogPanel>(p => p.Add(c => c.PollInterval, TimeSpan.FromMilliseconds(10)));

    private IRenderedComponent<BacklogPanel> RenderAndCheck()
    {
        var cut = Render();
        cut.Find("[data-testid=backlog-check]").Click();
        return cut;
    }

    [Fact]
    public async Task Check_shows_matches_and_which_rule_sets_will_change_mail()
    {
        await SeedRuleSetsAsync();

        var cut = RenderAndCheck();

        var result = cut.WaitForElement("[data-testid=backlog-check-result]").TextContent;
        Assert.Contains("3 messages", result, StringComparison.Ordinal);
        Assert.Contains("promo-cleanup", result, StringComparison.Ordinal);
        Assert.Contains("live", result, StringComparison.Ordinal);
        Assert.Contains("important-mail-guard", result, StringComparison.Ordinal);
        Assert.Contains("dry run", result, StringComparison.Ordinal);
        Assert.Contains("in:inbox", Assert.Single(Gmail.Calls, c => c.StartsWith("search:", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_asks_first_naming_the_live_rule_sets_then_starts_a_run()
    {
        await SeedRuleSetsAsync();
        var cut = RenderAndCheck();

        cut.WaitForElement("[data-testid=backlog-start]").Click();

        Assert.Null(await Db.Backlogs().GetActiveAsync());
        Assert.Contains("promo-cleanup", cut.Find("[data-testid=confirm-backlog]").TextContent, StringComparison.Ordinal);

        cut.Find("[data-testid=confirm-backlog-yes]").Click();

        cut.WaitForAssertion(() => Assert.Contains("0 of 3", cut.Find("[data-testid=backlog-run]").TextContent, StringComparison.Ordinal));
        var run = await Db.Backlogs().GetActiveAsync();
        Assert.Equal((3, "in:inbox"), (run!.Total, run.Query));
        Assert.Single(_jobs.Enqueued);
    }

    [Fact]
    public async Task With_no_live_rule_set_the_confirmation_says_it_only_records()
    {
        await Db.ActivateAsync(RuleSetSeeds.Load(RuleSetSeeds.PromoCleanup) with { Mode = RuleSetMode.DryRun });
        Gmail.Search = _ => ["n1"];
        var cut = RenderAndCheck();

        cut.WaitForElement("[data-testid=backlog-start]").Click();

        Assert.Contains("only records", cut.Find("[data-testid=confirm-backlog]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_error_on_start_is_shown_instead_of_breaking_the_page()
    {
        await SeedRuleSetsAsync();
        var cut = RenderAndCheck();
        cut.WaitForElement("[data-testid=backlog-start]").Click();
        Gmail.Search = _ => throw new HttpRequestException("Gmail is unreachable");

        cut.Find("[data-testid=confirm-backlog-yes]").Click();

        Assert.Contains("Gmail is unreachable", cut.WaitForElement("[data-testid=backlog-error]").TextContent, StringComparison.Ordinal);
        Assert.Null(await Db.Backlogs().GetActiveAsync());
    }

    [Fact]
    public async Task No_matches_offers_no_start()
    {
        await SeedRuleSetsAsync();
        Gmail.Search = _ => [];

        var cut = RenderAndCheck();

        cut.WaitForElement("[data-testid=backlog-none]");
        Assert.Empty(cut.FindAll("[data-testid=backlog-start]"));
    }

    [Fact]
    public async Task Too_many_matches_offers_no_start()
    {
        await SeedRuleSetsAsync();
        Options.Backlog.MaxMessages = 2;

        var cut = RenderAndCheck();

        Assert.Contains("2", cut.WaitForElement("[data-testid=backlog-too-many]").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("[data-testid=backlog-start]"));
    }

    [Fact]
    public async Task An_active_run_is_shown_with_cancel_instead_of_a_new_check()
    {
        var run = await Db.Backlogs().StartAsync("in:inbox", ["a", "b", "c"]);
        await Db.Backlogs().SetStatusAsync(run.Id, BacklogRunStatus.Waiting, "Waiting for room under the hourly cap of 100 changes.");

        var cut = Render();

        Assert.Contains("hourly cap", cut.Find("[data-testid=backlog-status]").TextContent, StringComparison.Ordinal);
        Assert.NotNull(cut.Find("[data-testid=backlog-cancel]"));
        Assert.Empty(cut.FindAll("[data-testid=backlog-check]"));
        Assert.Empty(cut.FindAll("[data-testid=backlog-start]"));
    }

    [Fact]
    public async Task Cancel_stops_the_active_run()
    {
        var run = await Db.Backlogs().StartAsync("in:inbox", ["a", "b", "c"]);
        var cut = Render();

        cut.Find("[data-testid=backlog-cancel]").Click();

        cut.WaitForAssertion(() => Assert.Equal(BacklogRunStatus.Cancelled, Db.Backlogs().GetAsync(run.Id).GetAwaiter().GetResult()!.Status));
        cut.WaitForAssertion(() => Assert.Contains("Cancelled", cut.Find("[data-testid=backlog-run]").TextContent, StringComparison.Ordinal));
        Assert.NotNull(cut.Find("[data-testid=backlog-check]"));
    }

    [Fact]
    public async Task Progress_updates_while_the_run_is_going()
    {
        var run = await Db.Backlogs().StartAsync("in:inbox", ["a", "b", "c"]);
        var cut = Render();
        Assert.Contains("0 of 3", cut.Find("[data-testid=backlog-run]").TextContent, StringComparison.Ordinal);

        await Db.Backlogs().AdvanceAsync(run.Id, failed: false);

        cut.WaitForAssertion(() => Assert.Contains("1 of 3", cut.Find("[data-testid=backlog-run]").TextContent, StringComparison.Ordinal), TimeSpan.FromSeconds(10));
    }
}
