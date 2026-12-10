using Microsoft.Extensions.Options;
using Nullbox.Core.Gmail;
using Nullbox.Core.Options;
using Nullbox.Core.Pipeline;
using Nullbox.Core.Rules;

namespace Nullbox.Web.Backlog;

/// <summary>An active rule set as a run would meet it: its mode, and how many of the matches it has already judged.</summary>
public sealed record BacklogRuleSetCheck(string Name, string Key, RuleSetMode Mode, int AlreadyJudged);

/// <summary>What running the rule sets over <see cref="Query"/> would take. <see cref="MessageIds"/> are oldest first.</summary>
public sealed record BacklogCheck(string Query, IReadOnlyList<string> MessageIds, bool TooMany, IReadOnlyList<BacklogRuleSetCheck> RuleSets, int JevCalls)
{
    public int Matched => MessageIds.Count;
}

/// <summary>Looks before a run over existing mail: the matches, each active rule set's mode, and the Jev calls left.</summary>
public sealed class BacklogPlanner(IGmailService gmail, IRuleSetStore ruleSets, IDecisionLog log, IOptions<NullboxOptions> options)
{
    /// <summary>What a blank search means.</summary>
    public const string DefaultQuery = "in:inbox";

    /// <summary>Most messages one run may take.</summary>
    public int MaxMessages => Math.Max(1, options.Value.Backlog.MaxMessages);

    /// <summary>
    /// Searches Gmail (one more than <see cref="BacklogSettings.MaxMessages"/>, to tell when there are too many) and
    /// counts, per active rule set, the matches its current version has already judged. A rule set skips those, so they
    /// cost no Jev call.
    /// </summary>
    public async Task<BacklogCheck> CheckAsync(string query, CancellationToken cancellationToken)
    {
        query = string.IsNullOrWhiteSpace(query) ? DefaultQuery : query.Trim();
        var max = MaxMessages;
        var found = await gmail.SearchAsync(query, max + 1, cancellationToken);
        if (found.Count > max)
        {
            return new BacklogCheck(query, [], true, [], 0);
        }

        IReadOnlyList<string> ids = [.. found.Reverse()]; // Gmail lists newest first; work oldest first, like the poller
        var checks = new List<BacklogRuleSetCheck>();
        foreach (var summary in await ruleSets.ListAsync(cancellationToken))
        {
            if (summary.ActiveVersion is null || await ruleSets.GetVersionAsync(summary.Name, null, cancellationToken) is not { } version)
            {
                continue;
            }

            var judged = await log.CountJudgedAsync(version.Key, ids, cancellationToken);
            checks.Add(new BacklogRuleSetCheck(version.Name, version.Key, version.Document.Mode, judged));
        }

        return new BacklogCheck(query, ids, false, checks, checks.Sum(c => ids.Count - c.AlreadyJudged));
    }
}
