using Nullbox.Core;
using Nullbox.Core.Rules;
using Nullbox.Core.SavedRules;
using Nullbox.Data;
using Nullbox.Jev;
using Nullbox.Web;
using Nullbox.Web.Auth;
using Nullbox.Web.Backlog;
using Nullbox.Web.Backup;
using Nullbox.Web.Bulk;
using Nullbox.Web.Cleanup;
using Nullbox.Web.Hosting;
using Nullbox.Web.Inbox;
using Nullbox.Web.Pipeline;
using Nullbox.Web.Settings;
using Nullbox.Web.Ui;

if (args is [HealthProbe.Flag, ..])
{
    var uri = args.Length > 1
        ? new Uri(args[1])
        : HealthProbe.DefaultUri(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS"));
    return await HealthProbe.RunAsync(uri);
}

if (args is [DataBackup.Flag, ..])
{
    return await DataBackup.RunCliAsync(args, Environment.GetEnvironmentVariable, Console.Out, Console.Error, DateTimeOffset.UtcNow);
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddNullboxRuntimeSettings();

builder.Services.AddNullboxOptions(builder.Configuration);
builder.Services.AddNullboxDataProtection(builder.Configuration);
builder.Services.AddNullboxHealthChecks();
builder.Services.AddNullboxLoginRateLimit();
builder.Services.AddNullboxForwardedHeaders(builder.Configuration);
builder.Services.AddAdminAuth();
builder.Services.AddNullboxJobs();
builder.Services.AddNullboxGmail(builder.Configuration);
builder.Services.AddNullboxData(NullboxHosting.ResolveDataDirectory(builder.Configuration));
builder.Services.AddNullboxInbox();
builder.Services.AddNullboxBulk();
builder.Services.AddNullboxCleanup();
builder.Services.AddNullboxBacklog();
builder.Services.AddNullboxJev(builder.Configuration, NullboxHosting.ResolveDataDirectory(builder.Configuration));
builder.Services.AddNullboxUi();

var app = builder.Build();

app.UseNullboxForwardedHeaders();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapNullboxHealthChecks();
app.MapNullboxMetrics();
app.MapGet("/api/info", () => Results.Ok(new { name = AppInfo.Name, version = AppInfo.Version }));
app.MapAdminAuthEndpoints();
app.MapNullboxDashboard();
app.MapGmailSettings();
app.MapGet("/schemas/ruleset.schema.json", () => Results.Text(RuleSetSchema.Text, "application/schema+json"));
app.MapGet(SavedRuleJson.SchemaUrl, () => Results.Text(SavedRuleJson.SchemaText, "application/schema+json"));
app.MapInboxEndpoints();
app.MapPipelineEndpoints();
app.MapBulkEndpoints();
app.MapCleanupEndpoints();
app.MapNullboxUi();

app.WarnIfAdminPasswordMissing();
app.LogDeleteLock();

await app.RunAsync();
return 0;

/// <summary>Exposed so integration tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
