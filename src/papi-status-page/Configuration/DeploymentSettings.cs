using Clc.Configuration;
using Clc.Deployment.AspNetCore;
using papi_status_page.Models;
using papi_status_page.Monitoring;

namespace papi_status_page.Configuration;

internal static class DeploymentSettings
{
    internal const string ApplicationId = "papi-status-page";
    internal const string DirectoryName = "clc-" + ApplicationId;

    internal static string ValidateFile(DeploymentValidationRequest request)
    {
        try
        {
            return Validate(ClcConfigurationReader.LoadFromFile(DirectoryName, request.ConfigurationPath));
        }
        catch (ClcConfigurationException error)
        {
            return "Configuration." + error.Reason;
        }
    }

    // Check the local startup snapshot only. Polaris outages belong on the dashboard.
    internal static string Validate(IConfiguration configuration)
    {
        try
        {
            var servers = ServerConfiguration.Read(configuration);
            if (servers.Count == 0) return "Servers.Empty";
            if (servers.Count > ServerMonitor.MaxServersPerSensor) return "Servers.ChannelLimitExceeded";

            int invalid = servers.FindIndex(server => !IsDeployable(server));
            return invalid < 0 ? null : $"Servers.{invalid + 1}.Invalid";
        }
        catch (FormatException)
        {
            return "Servers.InvalidFormat";
        }
    }

    private static bool IsDeployable(PapiServer server) =>
        ServerConfiguration.IsConfigured(server) &&
        Uri.TryCreate(server.Hostname, UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
        url.IsWellFormedOriginalString() &&
        !url.Host.Equals("papi.example.org", StringComparison.OrdinalIgnoreCase) &&
        !server.AccessId.Trim().Equals("<access ID>", StringComparison.OrdinalIgnoreCase) &&
        !server.AccessKey.Trim().Equals("<access key>", StringComparison.OrdinalIgnoreCase);
}
