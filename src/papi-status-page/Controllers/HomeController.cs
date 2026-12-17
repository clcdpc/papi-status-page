using Clc.Prtg;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using papi_status_page.Configuration;
using papi_status_page.Models;
using papi_status_page.Monitoring;
using System.Text;

namespace papi_status_page.Controllers
{
    public class HomeController : Controller
    {
        private readonly ServerMonitor monitor;
        private readonly Func<List<PapiServer>> readServers;
        private readonly Func<HttpRequest, Task<bool>> allowOverride;
        private readonly ILogger<HomeController> logger;

        public HomeController(ServerMonitor monitor, IConfiguration configuration, ILogger<HomeController> logger)
            : this(monitor, () => ServerConfiguration.Read(configuration),
                request => ApiKeyValidator.ValidateAsync(request, configuration), logger) { }

        internal HomeController(ServerMonitor monitor, Func<List<PapiServer>> readServers,
            Func<HttpRequest, Task<bool>> allowOverride, ILogger<HomeController> logger)
        {
            this.monitor = monitor;
            this.readServers = readServers;
            this.allowOverride = allowOverride;
            this.logger = logger;
        }

        public async Task<ActionResult> Index(string config = "", string format = "",
            string hostname = "", string accessId = "", string accessKey = "")
        {
            bool prtg = string.Equals(format, "prtg", StringComparison.OrdinalIgnoreCase);
            bool custom = !string.IsNullOrWhiteSpace(config) || !string.IsNullOrWhiteSpace(hostname)
                || !string.IsNullOrWhiteSpace(accessId) || !string.IsNullOrWhiteSpace(accessKey);

            if (custom)
            {
                try
                {
                    if (!await allowOverride(Request))
                        return Failure(prtg, "Custom server configuration requires a valid API key.");
                }
                catch (Exception ex)
                {
                    logger.LogError("API key service failed ({ErrorType})", ex.GetType().Name);
                    return Failure(prtg, "The API key service is unavailable.");
                }
            }

            List<PapiServer> servers;
            try
            {
                if (!custom)
                    servers = readServers();
                else if (!string.IsNullOrWhiteSpace(config))
                    servers = ServerConfiguration.ParseOverride(
                        Encoding.UTF8.GetString(Convert.FromBase64String(config)));
                else
                    servers = new List<PapiServer>
                    {
                        new PapiServer { Hostname = hostname, AccessId = accessId, AccessKey = accessKey }
                    };
            }
            catch (Exception ex) when (ex is JsonException or System.Text.Json.JsonException
                or FormatException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Unable to load {Source} server configuration", custom ? "custom" : "default");
                return Failure(prtg, "Unable to read the server configuration.");
            }

            if (servers.Count == 0)
            {
                logger.LogWarning("No PAPI servers in {Source} configuration", custom ? "custom" : "default");
                return Failure(prtg, "No PAPI servers configured.");
            }

            // Custom requests historically accept bare hostnames. Configured servers require absolute URLs.
            Predicate<PapiServer> isValid = custom
                ? ServerConfiguration.HasRequiredFields
                : ServerConfiguration.IsValidConfiguredServer;
            var invalid = new List<int>();
            for (int i = 0; i < servers.Count; i++)
                if (!isValid(servers[i])) invalid.Add(i + 1);

            string warning = null;
            if (invalid.Count > 0)
            {
                logger.LogWarning("Found {Count} invalid entries in {Source} server configuration",
                    invalid.Count, custom ? "custom" : "default");
                warning = $"Invalid server entries: {string.Join(", ", invalid)}. " +
                    "Check each hostname, access ID, access key and display order.";
                if (invalid.Count == servers.Count)
                    return Failure(prtg, warning);

                servers.RemoveAll(server => !isValid(server));
            }

            if (prtg && servers.Count > ServerMonitor.MaxServersPerSensor)
                return Failure(true, $"PRTG supports up to {SensorResult.MaxChannels} channels. " +
                    $"Split the server list into groups of at most {ServerMonitor.MaxServersPerSensor}.");

            var rows = await monitor.ScanAsync(servers, trackHealth: !custom);
            if (prtg)
            {
                var sensor = ServerMonitor.ToSensor(rows);
                if (warning != null)
                    return Failure(true, warning +
                        (sensor.Error ? " " + sensor.Text : ""));
                return Xml(sensor);
            }
            ViewData["CheckedAt"] = DateTimeOffset.UtcNow;
            ViewBag.ConfigurationError = warning;
            return View(rows.ToList());
        }

        private ActionResult Failure(bool prtg, string message)
        {
            if (prtg)
                return Xml(new SensorResult { Error = true, Text = message });

            ViewBag.ConfigurationError = message;
            return View("Index", new List<PapiStatusViewModel>());
        }

        private ContentResult Xml(SensorResult sensor) =>
            Content(sensor.ToString(), "application/xml");
    }
}
