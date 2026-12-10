using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nullbox.Core.Backlog;
using Nullbox.Core.Gmail;
using Nullbox.Core.Options;
using Nullbox.Tests.Pipeline;
using Nullbox.Web.Backlog;

namespace Nullbox.Tests.Backlog;

public static class BacklogTestServices
{
    /// <summary>What the Cleanup page's run panel needs, over a test database.</summary>
    public static void AddBacklogServices(this IServiceCollection services, PipelineDb db, IGmailService gmail, IBackgroundJobClient jobs)
    {
        services.AddTransient<IBacklogRunStore>(_ => db.Backlogs());
        services.AddTransient(sp => new BacklogPlanner(gmail, db.RuleSets(), db.Log(), sp.GetRequiredService<IOptions<NullboxOptions>>()));
        services.AddTransient(sp => new BacklogLauncher(sp.GetRequiredService<BacklogPlanner>(), db.Backlogs(), jobs));
    }
}
