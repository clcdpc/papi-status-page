using Clc.Deployment.AspNetCore;
using papi_status_page.Configuration;
using papi_status_page.Monitoring;

namespace papi_status_page;

internal static class StatusPageHost
{
    internal static void AddStatusPage(this WebApplicationBuilder builder)
    {
        // Direct builds keep gzip assets under obj. Development loads the build
        // manifest automatically, and published sites ship the files in wwwroot.
        if (!builder.Environment.IsDevelopment())
            builder.WebHost.UseStaticWebAssets();

        builder.Services.AddControllersWithViews();
        builder.Services.AddSingleton<ServerMonitor>();
    }

    internal static void MapStatusPage(this WebApplication app)
    {
        var identity = ClcApplicationIdentity.ReadFromAssembly(typeof(StatusPageHost).Assembly,
            DeploymentSettings.ApplicationId);
        var gate = new DeploymentReadinessGate();
        app.UseClcDeploymentReadiness(identity, app.Environment.EnvironmentName, gate);

        app.MapStaticAssets();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");

        if (DeploymentSettings.Validate(app.Configuration) == null)
            gate.MarkReady();
    }
}
