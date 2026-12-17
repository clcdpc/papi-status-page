using Clc.Configuration;
using Clc.Configuration.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using papi_status_page;
using papi_status_page.Configuration;
using papi_status_page.Controllers;
using papi_status_page.Monitoring;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

public class HostingTests
{
    private const string Servers = """
        {
          "Servers": [
            {"Name":"B & C","Hostname":"http://second.example.org:8080/papi","AccessId":"test","AccessKey":"test","DisplayOrder":2},
            {"Name":"A","Hostname":"https://first.example.org","AccessId":"test","AccessKey":"test","DisplayOrder":1}
          ]
        }
        """;

    private static async Task<WebApplication> StartAsync(string json = Servers,
        string environment = "Development", ServerMonitor monitor = null)
    {
        using var file = ClcConfigurationTesting.CreateJsonFile(json);
        var configuration = ClcConfigurationReader.LoadFromFile(DeploymentSettings.DirectoryName, file.FilePath);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HomeController).Assembly.GetName().Name,
            EnvironmentName = environment
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(configuration);
        builder.AddStatusPage();
        builder.Services.AddSingleton(monitor ?? new ServerMonitor(_ => new StatusPageTests.FakeChecks()));
        var app = builder.Build();
        app.MapStatusPage();
        await app.StartAsync();
        return app;
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Development")]
    public async Task ReadinessReportsBuildIdentityWithoutRunningPolarisChecks(string environment)
    {
        int calls = 0;
        var monitor = new ServerMonitor(_ =>
        {
            Interlocked.Increment(ref calls);
            return new StatusPageTests.FakeChecks { ThrowTimeout = true };
        });
        await using var app = await StartAsync(environment: environment, monitor: monitor);
        using var client = app.GetTestClient();
        var inputs = typeof(HostingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(a => a.Key, a => a.Value);
        bool qualified = !string.IsNullOrEmpty(inputs["ExpectedReleaseId"]);
        bool ready = qualified && environment != "Development";

        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(ready ? 200 : 503, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl.NoStore);
        Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement;
        Assert.Equal(2, data.GetProperty("readinessContractVersion").GetInt32());
        Assert.Equal(ready ? "ready" : "unavailable", data.GetProperty("status").GetString());
        Assert.Equal("papi-status-page", data.GetProperty("applicationId").GetString());
        Assert.Equal(environment, data.GetProperty("runtimeEnvironment").GetString());
        Assert.Equal(qualified ? inputs["ExpectedReleaseId"] : "synthetic-invalid",
            data.GetProperty("releaseId").GetString());
        Assert.Equal(qualified ? inputs["ExpectedSourceCommit"] : new string('0', 40),
            data.GetProperty("sourceCommit").GetString());
        Assert.Equal(0, calls);

        var scan = XElement.Parse(await client.GetStringAsync("/?format=prtg"));
        Assert.Equal("1", (string)scan.Element("error"));
        Assert.Equal(2, calls);
        using var afterFailure = await client.GetAsync("/health/ready");
        Assert.Equal(response.StatusCode, afterFailure.StatusCode);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("ftp://offline.invalid", "id", "key")]
    [InlineData("offline.invalid", "id", "key")]
    [InlineData("https://offline.invalid/bad path", "id", "key")]
    [InlineData("https://PAPI.example.org/papi", "id", "key")]
    [InlineData("https://offline.invalid", " <ACCESS ID> ", "key")]
    [InlineData("https://offline.invalid", "id", "<access key>")]
    public async Task InvalidUrlOrPlaceholderBlocksReadinessAndIsNeverScanned(
        string hostname, string accessId, string accessKey)
    {
        var server = new { Hostname = hostname, AccessId = accessId, AccessKey = accessKey };
        var json = JsonSerializer.Serialize(new { Servers = new[] { server } });
        int calls = 0;
        var monitor = new ServerMonitor(_ =>
        {
            Interlocked.Increment(ref calls);
            return new StatusPageTests.FakeChecks();
        });
        await using var app = await StartAsync(json, "Production", monitor);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(503, (int)response.StatusCode);

        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "error");
        Assert.Contains("Scan unavailable", html);
        Assert.DoesNotContain("<time", html);
        Assert.DoesNotContain("Checked at", html);
        Assert.Contains("Invalid server entries: 1", html);
        var sensor = XElement.Parse(await client.GetStringAsync("/?format=prtg"));
        Assert.Equal("1", (string)sensor.Element("error"));
        Assert.Empty(sensor.Elements("result"));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("""{"Servers":[]}""")]
    [InlineData("""{"Servers":[{"Hostname":"missing-fields.invalid"}]}""")]
    public async Task InvalidSettingsKeepReadinessClosedButAllowDashboardDiagnostics(string json)
    {
        await using var app = await StartAsync(json, "Production");
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(503, (int)response.StatusCode);
        Assert.DoesNotContain("missing-fields", await response.Content.ReadAsStringAsync());
        var html = await client.GetStringAsync("/");
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains("Scan unavailable", html);
        Assert.DoesNotContain("<time", html);
        Assert.DoesNotContain("Checked at", html);
        Assert.DoesNotContain("0 of 0 healthy", html);
        AssertStatusIcon(html, "error");
    }

    private static void AssertStatusIcon(string html, string status)
    {
        Assert.Contains($"rel=\"icon\" type=\"image/svg+xml\" href=\"/status-{status}.svg", html);
        Assert.Contains($"src=\"/status-{status}.svg", html);
    }

    [Fact]
    public async Task WallboardRendersOrderedCardsAndEveryCheckIncludingKeyValidation()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "healthy");
        Assert.Contains("2 of 2 healthy", html);
        Assert.Contains("8 / 8 checks passed", html);
        Assert.DoesNotContain("failed check", html);
        Assert.Contains("<h2>A</h2>", html);
        Assert.Contains("<h2>B &amp; C</h2>", html);
        Assert.True(html.IndexOf("<h2>A", StringComparison.Ordinal) < html.IndexOf("<h2>B", StringComparison.Ordinal));
        Assert.Contains("v7.0", html);
        Assert.Contains("API version", html);
        Assert.Contains("API key", html);
        Assert.Contains("Organizations", html);
        Assert.Contains("Bib search", html);
        foreach (var timing in new[] { "10 ms", "20 ms", "30 ms", "40 ms" })
            Assert.Contains(timing, html);
        Assert.Contains("<time datetime=", html);
        Assert.Contains("discourse.clcohio.org", html);
    }

    [Fact]
    public async Task WallboardUsesLocalStylesAndServesBothStatusIcons()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        Assert.DoesNotContain("bootstrap", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/css/site.css", html);
        using var css = await client.GetAsync("/css/site.css");
        css.EnsureSuccessStatusCode();
        Assert.Equal("text/css", css.Content.Headers.ContentType.MediaType);
        foreach (var (state, color) in new[] { ("healthy", "#aff584"), ("error", "#ff866c") })
        {
            using var icon = await client.GetAsync($"/status-{state}.svg");
            icon.EnsureSuccessStatusCode();
            Assert.Equal("image/svg+xml", icon.Content.Headers.ContentType.MediaType);
            var svg = XElement.Parse(await icon.Content.ReadAsStringAsync());
            Assert.Equal(color, (string)svg.Element(svg.Name.Namespace + "circle").Attribute("fill"));
        }
    }

    [Theory]
    [InlineData("/css/site.css", "text/css")]
    [InlineData("/status-healthy.svg", "image/svg+xml")]
    [InlineData("/status-error.svg", "image/svg+xml")]
    public async Task ProductionBuildServesCompleteGzipAssets(string path, string mediaType)
    {
        await using var app = await StartAsync(environment: "Production");
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br, zstd");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(body);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("gzip", Assert.Single(response.Content.Headers.ContentEncoding));

        using var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        await gzip.CopyToAsync(decoded);
        var original = await client.GetByteArrayAsync(path);
        Assert.NotEmpty(original);
        Assert.Equal(original, decoded.ToArray());
    }

    [Fact]
    public void WebBuildExcludesBootstrapFromTheStaticAssetManifest()
    {
        // Check the build output directly. The development file server can also
        // serve untracked files left in wwwroot by older builds.
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "papi-status-page.staticwebassets.endpoints.json");
        using var manifest = JsonDocument.Parse(System.IO.File.ReadAllBytes(path));
        var routes = manifest.RootElement.GetProperty("Endpoints").EnumerateArray()
            .Select(endpoint => endpoint.GetProperty("Route").GetString()).ToList();
        Assert.Contains("css/site.css", routes);
        Assert.DoesNotContain(routes, route => route.Contains("bootstrap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WallboardShowsTheFailedCheckAndRecoversOnTheNextScan()
    {
        var checks = new StatusPageTests.FakeChecks { ThrowTimeout = true };
        var monitor = new ServerMonitor(server => server.Name == "A" ? checks : new StatusPageTests.FakeChecks());
        await using var app = await StartAsync(monitor: monitor);
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "error");
        Assert.Contains("1 of 2 healthy", html);
        Assert.Contains("01 failed check", html);
        Assert.Contains("<time datetime=", html);
        Assert.Contains("7 / 8 checks passed", html);
        Assert.Contains("A / API version", html);
        Assert.Contains("Request timed out", html);
        Assert.Contains("N/A", html);
        Assert.Contains("class=\"segment failed\"", html);
        Assert.Contains("Degraded", html);

        checks.ThrowTimeout = false;
        var recovered = await client.GetStringAsync("/");
        AssertStatusIcon(recovered, "healthy");
        Assert.Contains("2 of 2 healthy", recovered);
        Assert.DoesNotContain("Request timed out", recovered);
        Assert.DoesNotContain("class=\"segment failed\"", recovered);
    }

    [Fact]
    public async Task WallboardCountsIndividualFailuresAndEncodesDiagnosticLabels()
    {
        var monitor = new ServerMonitor(server => server.Name == "A"
            ? new StatusPageTests.FakeChecks()
            : new StatusPageTests.FakeChecks { KeyResult = null, SearchResult = null });
        await using var app = await StartAsync(monitor: monitor);
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "error");
        Assert.Contains("1 of 2 healthy", html);
        Assert.Contains("02 failed checks", html);
        Assert.Contains("6 / 8 checks passed", html);
        Assert.Contains("B &amp; C / API key", html);
        Assert.Contains("B &amp; C / Bib search", html);
        Assert.Equal(2, html.Split("class=\"segment failed\"").Length - 1);
    }

    [Fact]
    public async Task WallboardShowsSetupFailuresWithoutInventingTimings()
    {
        var monitor = new ServerMonitor(_ => throw new InvalidOperationException("private detail"));
        await using var app = await StartAsync(monitor: monitor);
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "error");
        Assert.Contains("0 of 2 healthy", html);
        Assert.Contains("0 / 2 checks passed", html);
        Assert.Contains("Client setup", html);
        Assert.DoesNotContain("private detail", html);
        Assert.DoesNotContain("0 ms", html);
    }

    [Theory]
    [InlineData("/?format=prtg")]
    [InlineData("/Home/Index?format=PRTG")]
    public async Task ExistingSensorUrlsReturnTimingChannels(string path)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/xml", response.Content.Headers.ContentType.MediaType);
        var xml = XElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Null(xml.Element("error"));
        var names = xml.Elements("result").Select(result => (string)result.Element("channel")).ToList();
        Assert.Equal(6, names.Count);
        Assert.Contains("B & C BibKeywordSearch", names);
        Assert.Equal("A ApiVersionGet", names[0]);
    }

    [Fact]
    public async Task RejectedOverrideDoesNotShowAScanTime()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/?hostname=custom.example.org");
        Assert.Contains("requires a valid API key", html);
        Assert.DoesNotContain("<time", html);
        Assert.DoesNotContain("Checked at", html);
    }

    [Fact]
    public async Task OverridesRequireAnApiKeyAndDefaultScansRemainIndependentOfSql()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        const string path = "/?format=prtg&hostname=custom.example.org";
        var xml = XElement.Parse(await client.GetStringAsync(path));
        Assert.Equal("1", (string)xml.Element("error"));
        Assert.Contains("requires a valid API key", (string)xml.Element("text"));
        client.DefaultRequestHeaders.Add("x-api-key", "test-only");
        xml = XElement.Parse(await client.GetStringAsync(path));
        Assert.Contains("service is unavailable", (string)xml.Element("text"));
        AssertStatusIcon(await client.GetStringAsync("/"), "healthy");
    }

    [Fact]
    public async Task LegacyQueryAndFormRequestsStillRecognizeAnApiKey()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        const string path = "/?format=prtg&hostname=custom.example.org";
        // No SQL settings in the fixture, so a supplied key reaches the unavailable service.
        var query = await client.GetStringAsync(path + "&api_key=test-only");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["api_key"] = "test-only" });
        using var response = await client.PostAsync(path, form);
        response.EnsureSuccessStatusCode();
        foreach (var output in new[] { query, await response.Content.ReadAsStringAsync() })
        {
            var xml = XElement.Parse(output);
            Assert.Equal("1", (string)xml.Element("error"));
            Assert.Contains("service is unavailable", (string)xml.Element("text"));
            Assert.DoesNotContain("test-only", output);
        }
    }

    [Fact]
    public async Task InvalidConfiguredEntriesKeepTheirPositionsAndFailTheSensor()
    {
        const string json = """
            {"Servers":[null,{"Name":"Good","Hostname":"https://example.org","AccessId":"test","AccessKey":"test"},
                        {"DisplayOrder":"invalid"},
                        {"Name":"Example","Hostname":"https://other.example.org","AccessId":"test","AccessKey":"<access key>"}]}
            """;
        await using var app = await StartAsync(json);
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        AssertStatusIcon(html, "error");
        Assert.Contains("Scan incomplete", html);
        Assert.Contains("<time datetime=", html);
        Assert.DoesNotContain("1 of 1 healthy", html);
        Assert.Contains("Invalid server entries: 1, 3, 4", html);
        Assert.DoesNotContain("<h2>Example</h2>", html);
        Assert.Contains("<h2>Good</h2>", html);
        var sensor = XElement.Parse(await client.GetStringAsync("/?format=prtg"));
        Assert.Equal("1", (string)sensor.Element("error"));
        Assert.Empty(sensor.Elements("result"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[9]")]
    [InlineData("""{"Order":3}""")]
    [InlineData("\"0x10\"")]
    [InlineData("2147483648")]
    public async Task InvalidDisplayOrderIsReportedWithoutHidingValidServers(string order)
    {
        string json = $$"""
            {"Servers":[
              {"Name":"Good","Hostname":"https://first.example.org","AccessId":"test","AccessKey":"test"},
              {"displayOrder":{{order}},"Name":"Bad","Hostname":"https://second.example.org","AccessId":"test","AccessKey":"test"}
            ]}
            """;
        await using var app = await StartAsync(json);
        using var client = app.GetTestClient();
        var html = await client.GetStringAsync("/");
        Assert.Contains("Invalid server entries: 2", html);
        Assert.Contains("<h2>Good</h2>", html);
        Assert.DoesNotContain("<h2>Bad</h2>", html);
        var sensor = XElement.Parse(await client.GetStringAsync("/?format=prtg"));
        Assert.Equal("1", (string)sensor.Element("error"));
        Assert.Contains("Invalid server entries: 2", (string)sensor.Element("text"));
        Assert.Empty(sensor.Elements("result"));
    }

    [Fact]
    public void DisplayOrderDefaultsTo99AndAcceptsSignedBase10Integers()
    {
        using var file = ClcConfigurationTesting.CreateJsonFile("""
            {"Servers":[{"Name":"Default"},{"DisplayOrder":0},{"DisplayOrder":"-2"},{"DisplayOrder":2147483647}]}
            """);
        var configuration = ClcConfigurationReader.LoadFromFile(DeploymentSettings.DirectoryName, file.FilePath);
        var servers = ServerConfiguration.Read(configuration);
        Assert.Equal(new[] { 99, 0, -2, int.MaxValue }, servers.Select(s => s.DisplayOrder));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("invalid json")]
    public void InvalidOperationalFilesFailBeforeTheHostStarts(string json)
    {
        using var file = ClcConfigurationTesting.CreateJsonFile(json);
        Assert.Throws<ClcConfigurationException>(() =>
            ClcConfigurationReader.LoadFromFile(DeploymentSettings.DirectoryName, file.FilePath));
    }

    [Fact]
    public async Task CheckFailureAndRecoveryLogOnceAndIgnoreCustomRequests()
    {
        var logger = new RecordingLogger();
        var checks = new StatusPageTests.FakeChecks { ThrowTimeout = true };
        var monitor = new ServerMonitor(_ => checks, logger);
        var servers = new[] { new papi_status_page.Models.PapiServer { Name = "Main", AccessKey = "test-only" } };
        await monitor.ScanAsync(servers, trackHealth: false);
        Assert.Empty(logger.Messages);
        await monitor.ScanAsync(servers);
        await monitor.ScanAsync(servers);
        checks.ThrowTimeout = false;
        await monitor.ScanAsync(servers);
        await monitor.ScanAsync(servers);
        Assert.Collection(logger.Messages,
            message => Assert.Contains("Main ApiVersionGet failed", message),
            message => Assert.Contains("Main ApiVersionGet recovered", message));
        Assert.All(logger.Messages, message => Assert.DoesNotContain("test-only", message));
    }

    [Fact]
    public async Task ClientSetupLogsEachFailureAndRecoveryOnce()
    {
        var logger = new RecordingLogger();
        var servers = new[] { new papi_status_page.Models.PapiServer { Name = "Main" } };
        bool failSetup = true;
        var monitor = new ServerMonitor(_ => failSetup
            ? throw new InvalidOperationException()
            : new StatusPageTests.FakeChecks(), logger);

        await monitor.ScanAsync(servers);
        await monitor.ScanAsync(servers);
        failSetup = false;
        await monitor.ScanAsync(servers, trackHealth: false);
        Assert.Single(logger.Messages);
        var row = Assert.Single(await monitor.ScanAsync(servers));
        Assert.True(row.State);
        Assert.Equal(4, row.Checks.Count);
        await monitor.ScanAsync(servers);
        failSetup = true;
        await monitor.ScanAsync(servers);
        Assert.Collection(logger.Messages,
            message => Assert.Contains("Main Client setup failed", message),
            message => Assert.Contains("Main Client setup recovered", message),
            message => Assert.Contains("Main Client setup failed", message));
    }

    [Fact]
    public async Task ClientSetupRecoversEvenWhenAnApiCheckStillFails()
    {
        var logger = new RecordingLogger();
        var servers = new[] { new papi_status_page.Models.PapiServer { Name = "Main" } };
        bool failSetup = false;
        var monitor = new ServerMonitor(_ => failSetup
            ? throw new InvalidOperationException()
            : new StatusPageTests.FakeChecks { ThrowTimeout = true }, logger);

        await monitor.ScanAsync(servers);
        failSetup = true;
        await monitor.ScanAsync(servers);
        failSetup = false;
        await monitor.ScanAsync(servers);
        Assert.Collection(logger.Messages,
            message => Assert.Contains("Main ApiVersionGet failed", message),
            message => Assert.Contains("Main Client setup failed", message),
            message => Assert.Contains("Main Client setup recovered", message));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OverlappingScansRetainTheNewestConfiguredHealth(bool newerFails, bool trackNewer)
    {
        var logger = new RecordingLogger();
        var servers = new[] { new papi_status_page.Models.PapiServer { Name = "Main" } };
        var timeout = TimeSpan.FromSeconds(10);
        var reachedSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSearch = new ManualResetEventSlim();
        var checks = new StatusPageTests.FakeChecks
        {
            ThrowTimeout = !newerFails,
            BeforeSearch = () =>
            {
                // The older scan already has its version result. Let the newer scan finish first.
                reachedSearch.SetResult();
                if (!releaseSearch.Wait(timeout)) throw new TimeoutException();
            }
        };
        var monitor = new ServerMonitor(_ => checks, logger);
        var older = monitor.ScanAsync(servers);
        try
        {
            await reachedSearch.Task.WaitAsync(timeout);
            checks = new StatusPageTests.FakeChecks { ThrowTimeout = newerFails };
            var newer = await monitor.ScanAsync(servers, trackHealth: trackNewer).WaitAsync(timeout);
            Assert.Equal(!newerFails, Assert.Single(newer).State);
        }
        finally
        {
            releaseSearch.Set();
        }
        Assert.Equal(newerFails, Assert.Single(await older.WaitAsync(timeout)).State);

        bool expectedFailure = trackNewer ? newerFails : !newerFails;
        if (expectedFailure)
            Assert.Contains("Main ApiVersionGet failed", Assert.Single(logger.Messages));
        else
            Assert.Empty(logger.Messages);

        // Confirming the last configured result must not emit another transition.
        int count = logger.Messages.Count;
        checks.ThrowTimeout = expectedFailure;
        await monitor.ScanAsync(servers);
        Assert.Equal(count, logger.Messages.Count);
    }

    private sealed class RecordingLogger : ILogger<ServerMonitor>
    {
        public List<string> Messages { get; } = new();
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable BeginScope<TState>(TState state) => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception error,
            Func<TState, Exception, string> format) => Messages.Add(format(state, error));
    }
}
