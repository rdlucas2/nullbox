using Microsoft.Extensions.Options;
using Nullbox.Core.Options;
using Nullbox.Core.Pipeline;
using Nullbox.Core.Rules;
using Nullbox.Tests.Inbox;
using Nullbox.Tests.Pipeline;
using Nullbox.Web.Backlog;

namespace Nullbox.Tests.Backlog;

public sealed class BacklogPlannerTests : IAsyncLifetime
{
    private readonly PipelineDb _db = new();
    private readonly FakeInboxGmail _gmail = new() { Search = _ => ["n3", "n2", "n1"] }; // Gmail lists newest first
    private readonly NullboxOptions _options = new();
    private string _promoKey = string.Empty;
    private string _guardKey = string.Empty;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        _promoKey = (await _db.ActivateAsync(RuleSetSeeds.Load(RuleSetSeeds.PromoCleanup) with { Mode = RuleSetMode.Live })).Key;
        _guardKey = (await _db.ActivateAsync(RuleSetSeeds.Load(RuleSetSeeds.ImportantMailGuard) with { Mode = RuleSetMode.DryRun })).Key;
    }

    public Task DisposeAsync() => _db.DisposeAsync();

    private BacklogPlanner Planner() => new(_gmail, _db.RuleSets(), _db.Log(), Options.Create(_options));

    [Fact]
    public async Task Check_lists_matches_oldest_first_with_each_rule_set_mode_and_the_jev_calls_left()
    {
        await _db.Log().RecordAsync(new DecisionRecord("n1", _guardKey, RuleSetMode.DryRun, DecisionOutcome.DryRun, [], [], [], "jev", "{}", _db.Time.GetUtcNow()));

        var check = await Planner().CheckAsync("in:inbox", default);

        Assert.Equal(["n1", "n2", "n3"], check.MessageIds);
        Assert.Equal(3, check.Matched);
        Assert.False(check.TooMany);
        var promo = Assert.Single(check.RuleSets, r => r.Name == RuleSetSeeds.PromoCleanup);
        var guard = Assert.Single(check.RuleSets, r => r.Name == RuleSetSeeds.ImportantMailGuard);
        Assert.Equal((_promoKey, RuleSetMode.Live, 0), (promo.Key, promo.Mode, promo.AlreadyJudged));
        Assert.Equal((_guardKey, RuleSetMode.DryRun, 1), (guard.Key, guard.Mode, guard.AlreadyJudged));
        Assert.Equal(5, check.JevCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_query_searches_the_inbox(string query)
    {
        var check = await Planner().CheckAsync(query, default);

        Assert.Equal("in:inbox", check.Query);
        Assert.Contains("search:in:inbox", _gmail.Calls);
    }

    [Fact]
    public async Task More_than_MaxMessages_is_too_many()
    {
        _options.Backlog.MaxMessages = 2;

        var check = await Planner().CheckAsync("in:inbox", default);

        Assert.True(check.TooMany);
        Assert.Equal(0, check.Matched);
        Assert.Empty(check.RuleSets);
    }

    [Fact]
    public async Task No_matches_is_an_empty_check()
    {
        _gmail.Search = _ => [];

        var check = await Planner().CheckAsync("label:nothing", default);

        Assert.Equal((0, 0, false), (check.Matched, check.JevCalls, check.TooMany));
    }
}
