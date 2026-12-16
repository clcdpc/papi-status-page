using Clc.Configuration.Testing;
using papi_status_page.Configuration;
using papi_status_page.Controllers;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

public class DeploymentCommandTests
{
    private const string Server = """{"Hostname":"https://offline.invalid","AccessId":"test","AccessKey":"private-test-value"}""";

    private static Task<(int ExitCode, string Output)> RunAsync(params string[] args) =>
        RunDotnetAsync([typeof(HomeController).Assembly.Location, .. args]);

    private static ProcessStartInfo CreateDotnetStartInfo(string hostPath) =>
        new(string.IsNullOrWhiteSpace(hostPath) ? "dotnet" : hostPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

    [Fact]
    public void ChildCommandsUseTheSuppliedDotnetHostEvenWhenThePathContainsSpaces()
    {
        var host = Path.Combine(AppContext.BaseDirectory, "Pinned SDK", "dotnet.exe");
        Assert.Equal(host, CreateDotnetStartInfo(host).FileName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ChildCommandsUsePathWhenNoDotnetHostIsSupplied(string host)
    {
        Assert.Equal("dotnet", CreateDotnetStartInfo(host).FileName);
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(params string[] args)
    {
        var start = CreateDotnetStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Empty(await error);
            return (process.ExitCode, (await output).Trim());
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    [Theory]
    [InlineData("v0-0-0", true)]
    [InlineData("v9999-9999-9999", true)]
    [InlineData("v0-1-0-dev-1", true)]
    [InlineData("v1-2-3-beta-10", true)]
    [InlineData("v1-2-3-rc-9998", true)]
    [InlineData("v01-2-3", false)]
    [InlineData("v1-00-3", false)]
    [InlineData("v1-2-10000", false)]
    [InlineData("v1-2-3-dev-0", false)]
    [InlineData("v1-2-3-beta-01", false)]
    [InlineData("v1-2-3-rc-9999", false)]
    [InlineData("v1-2-3-dev-10000", false)]
    [InlineData("v1-2-3-alpha-1", false)]
    [InlineData("v1.2.3", false)]
    public async Task BuildAcceptsOnlyCanonicalToolkitReleaseIds(string releaseId, bool valid)
    {
        var project = Path.Combine(AppContext.BaseDirectory, "BuildInputs", "papi-status-page.csproj");
        var result = await RunDotnetAsync("msbuild", project, "-nologo", "-t:ValidateDeploymentIdentity",
            "-p:Configuration=Release", "-p:ClcApplicationId=papi-status-page",
            "-p:ClcReleaseId=" + releaseId, "-p:ClcSourceCommit=" + new string('a', 40));
        Assert.Equal(valid ? 0 : 1, result.ExitCode);
        if (!valid) Assert.Contains("ClcReleaseId", result.Output);
    }

    [Fact]
    public async Task DiscoveryUsesTheCommissionedApplicationRoot()
    {
        var result = await RunAsync("--clc-appdata-directory");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "clc-papi-status-page"), result.Output);
    }

    [Fact]
    public async Task InvalidValidationArgumentsTakePrecedenceOverDiscovery()
    {
        var result = await RunAsync("--clc-appdata-directory", "--validate-deployment");
        Assert.Equal(1, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        var response = document.RootElement;
        Assert.Equal(2, response.GetProperty("validationContractVersion").GetInt32());
        Assert.False(response.GetProperty("valid").GetBoolean());
        Assert.Equal("InvalidValidationArguments", response.GetProperty("diagnostic").GetString());
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Staging", false)]
    public async Task CommandValidatesOnlyTheSuppliedFileAndReturnsOneSafeResponse(string environment, bool valid)
    {
        using var file = ClcConfigurationTesting.CreateJsonFile(
            valid ? """{"Servers":[""" + Server + "]}" : """{"Servers":[null,""" + Server + "]}");
        var original = File.ReadAllBytes(file.FilePath);
        var result = await RunAsync("--validate-deployment", "--configuration-path", file.FilePath,
            "--environment", environment);
        Assert.Equal(original, File.ReadAllBytes(file.FilePath));
        Assert.Equal(valid ? 0 : 1, result.ExitCode);
        Assert.DoesNotContain("private-test-value", result.Output);
        Assert.DoesNotContain(file.FilePath, result.Output);
        using var document = JsonDocument.Parse(result.Output);
        var response = document.RootElement;
        Assert.Equal(2, response.GetProperty("validationContractVersion").GetInt32());
        Assert.Equal(valid, response.GetProperty("valid").GetBoolean());
        Assert.Equal(valid ? null : "Servers.1.Invalid", response.GetProperty("diagnostic").GetString());
    }

    [Fact]
    public void MalformedJsonDoesNotExposeTheFileOrItsContents()
    {
        using var file = ClcConfigurationTesting.CreateJsonFile("""{"Servers":private-test-value}""");
        var diagnostic = DeploymentSettings.ValidateFile(new(file.FilePath, "Production"));
        Assert.StartsWith("Configuration.", diagnostic);
        Assert.DoesNotContain("private-test-value", diagnostic);
        Assert.DoesNotContain(file.FilePath, diagnostic);
    }

    [Fact]
    public void MissingFileIsNotCreated()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Assert.Equal("Configuration.MissingFile", DeploymentSettings.ValidateFile(new(path, "Production")));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("{}", "Servers.Empty")]
    [InlineData("""{"Servers":[]}""", "Servers.Empty")]
    [InlineData("""{"Servers":{"bad":{}}}""", "Servers.InvalidFormat")]
    [InlineData("""{"Servers":[{"AccessId":"a","AccessKey":"b"}]}""", "Servers.1.Invalid")]
    [InlineData("""{"Servers":[{"Hostname":"https://offline.invalid","AccessKey":"b"}]}""", "Servers.1.Invalid")]
    [InlineData("""{"Servers":[{"Hostname":"https://offline.invalid","AccessId":"a","AccessKey":" "}]}""", "Servers.1.Invalid")]
    [InlineData("""{"Servers":[{"Hostname":"https://offline.invalid","AccessId":"a","AccessKey":"b","DisplayOrder":"0x10"}]}""", "Servers.1.Invalid")]
    public void RejectsInvalidServerLists(string json, string diagnostic)
    {
        using var file = ClcConfigurationTesting.CreateJsonFile(json);
        Assert.Equal(diagnostic, DeploymentSettings.ValidateFile(new(file.FilePath, "Production")));
    }

    [Fact]
    public async Task CommandRejectsTheUneditedExample()
    {
        var example = Path.Combine(AppContext.BaseDirectory, "application.Example.json");
        var result = await RunAsync("--validate-deployment", "--configuration-path", example,
            "--environment", "Production");
        Assert.Equal(1, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal("Servers.1.Invalid", document.RootElement.GetProperty("diagnostic").GetString());
    }

    [Theory]
    [InlineData("https://", "id", "key")]
    [InlineData("ftp://offline.invalid", "id", "key")]
    [InlineData("not a URL", "id", "key")]
    [InlineData("offline.invalid", "id", "key")]
    [InlineData("https://offline.invalid/bad path", "id", "key")]
    [InlineData("https://papi.example.org", "id", "key")]
    [InlineData("https://offline.invalid", "<access ID>", "key")]
    [InlineData("https://offline.invalid", "id", "<access key>")]
    public void RejectsMalformedUrlsAndRemainingExampleValues(string hostname, string accessId, string accessKey)
    {
        var second = JsonSerializer.Serialize(new { Hostname = hostname, AccessId = accessId, AccessKey = accessKey });
        using var file = ClcConfigurationTesting.CreateJsonFile($$"""{"Servers":[{{Server}},{{second}}]}""");
        Assert.Equal("Servers.2.Invalid", DeploymentSettings.ValidateFile(new(file.FilePath, "Production")));
    }

    [Theory]
    [InlineData(16, null)]
    [InlineData(17, "Servers.ChannelLimitExceeded")]
    public void EnforcesPrtgCapacityWithoutContactingPolaris(int count, string diagnostic)
    {
        var servers = string.Join(",", Enumerable.Repeat(Server, count));
        using var file = ClcConfigurationTesting.CreateJsonFile("""{"Servers":[""" + servers + "]}");
        Assert.Equal(diagnostic, DeploymentSettings.ValidateFile(new(file.FilePath, "Production")));
    }
}
