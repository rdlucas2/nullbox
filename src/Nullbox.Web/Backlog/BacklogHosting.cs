namespace Nullbox.Web.Backlog;

public static class BacklogHosting
{
    /// <summary>Running the rule sets over existing mail: the check, the launcher, the step job and the resumer.</summary>
    public static IServiceCollection AddNullboxBacklog(this IServiceCollection services)
    {
        services.AddScoped<BacklogPlanner>();
        services.AddScoped<BacklogLauncher>();
        services.AddTransient<BacklogStepJob>();
        services.AddHostedService<BacklogResumer>();
        return services;
    }
}
