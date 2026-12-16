using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;
using YamlDotNet.RepresentationModel;

public class ReleaseWorkflowTests
{
    private static string Input(string name) => Path.Combine(AppContext.BaseDirectory, "BuildInputs", name);
    private static JsonNode Configuration() => JsonNode.Parse(File.ReadAllText(Input("release.json")));

    private static YamlNode Workflow(string name)
    {
        using var reader = File.OpenText(Input(name));
        var stream = new YamlStream();
        stream.Load(reader);
        return Assert.Single(stream.Documents).RootNode;
    }

    private static string[] Keys(YamlNode node) =>
        ((YamlMappingNode)node).Children.Keys.Select(key => key.ToString()).Order(StringComparer.Ordinal).ToArray();

    private static string[] Values(YamlNode node) =>
        ((YamlSequenceNode)node).Children.Select(value => value.ToString()).ToArray();

    [Fact]
    public void ConventionalBuildQualifiesBothProjectsAndRequiresConfigurationValidation()
    {
        var config = Configuration();
        Assert.Equal(4, (int)config["contractVersion"]);
        Assert.Equal(4, (int)config["requiredToolkitContractVersion"]);
        Assert.Equal("papi-status-page", (string)config["applicationId"]);
        Assert.Equal("clcdpc/papi-status-page", (string)config["repository"]);
        Assert.Equal("master", (string)config["integrationBranch"]);
        Assert.Equal("Production", (string)config["devRuntimeEnvironment"]);
        Assert.True((bool)config["validateConfiguration"]);
        Assert.Equal("src/papi-status-page/papi-status-page.csproj", (string)config["project"]);
        Assert.Equal("src/StatusPage.Tests/StatusPage.Tests.csproj", (string)config["testProject"]);
        Assert.Equal(".github/workflows/build.yml", (string)config["producer"]["workflowPath"]);
        Assert.Equal("build", (string)config["producer"]["job"]);
        Assert.Equal("package / build", (string)config["producer"]["jobName"]);
    }

    [Fact]
    public void OnlyVersionTagsPassTheQualifiedArtifactToPublication()
    {
        var workflow = Workflow("build.yml");
        Assert.Equal(new[] { "push" }, Keys(workflow["on"]));
        Assert.Equal(new[] { "tags" }, Keys(workflow["on"]["push"]));
        Assert.Equal(new[] { "v*" }, Values(workflow["on"]["push"]["tags"]));
        Assert.Equal("read", workflow["permissions"]["contents"].ToString());
        Assert.Equal("write", workflow["permissions"]["id-token"].ToString());
        var revision = (string)Configuration()["orchestration"]["sharedRevision"];
        Assert.Matches("^[a-f0-9]{40}$", revision);
        var jobs = workflow["jobs"];
        Assert.Equal(new[] { "package", "publication" }, Keys(jobs));
        const string prefix = "clcdpc/clc-deployment/.github/workflows/application-";
        Assert.Equal(prefix + "build.yml@" + revision, jobs["package"]["uses"].ToString());
        Assert.Equal(prefix + "release.yml@" + revision, jobs["publication"]["uses"].ToString());
        Assert.Equal("package", jobs["publication"]["needs"].ToString());
        Assert.Equal("write", jobs["publication"]["permissions"]["contents"].ToString());
        foreach (var job in new[] { "package", "publication" })
        {
            Assert.Equal("${{ github.ref_name }}", jobs[job]["with"]["reference"].ToString());
            Assert.Equal("${{ github.sha }}", jobs[job]["with"]["source-commit"].ToString());
        }
        foreach (var output in new[] { "producer-run-id", "producer-run-attempt", "artifact-id" })
            Assert.Equal("${{ fromJSON(needs.package.outputs." + output + ") }}",
                jobs["publication"]["with"][output].ToString());
    }

    [Fact]
    public void CommissioningRequiresAdmissionAndSharesTheReleaseTarget()
    {
        var workflow = Workflow("initialize-deployment.yml");
        Assert.Equal(new[] { "workflow_dispatch" }, Keys(workflow["on"]));
        var inputs = workflow["on"]["workflow_dispatch"]["inputs"];
        Assert.Equal(new[] { "DEV", "Production" }, Values(inputs["target"]["options"]));
        Assert.Equal("Preview", inputs["operation"]["default"].ToString());
        Assert.Equal(new[] { "Preview", "Initialize", "Validate" }, Values(inputs["operation"]["options"]));

        var config = Configuration();
        var jobs = workflow["jobs"];
        var admission = jobs["admit"];
        Assert.Equal("ubuntu-latest", admission["runs-on"].ToString());
        Assert.DoesNotContain("environment", Keys(admission));
        var env = admission["steps"][0]["env"];
        Assert.Equal((string)config["applicationId"], env["APPLICATION_ID"].ToString());
        Assert.Equal((string)config["repository"], env["CONSUMER_REPOSITORY"].ToString());
        Assert.Equal("${{ github.ref_protected }}", env["REF_PROTECTED"].ToString());
        Assert.Equal("${{ steps.admit.outputs.target-id }}", admission["outputs"]["target-id"].ToString());

        var host = jobs["host"];
        const string target = "${{ needs.admit.outputs.target-id }}";
        Assert.Equal("admit", host["needs"].ToString());
        Assert.Equal(target, host["environment"]["name"].ToString());
        Assert.Equal("false", host["environment"]["deployment"].ToString());
        Assert.Equal(new[] { "self-hosted", "Windows", "X64", target }, Values(host["runs-on"]));
        Assert.Equal("clc-application-${{ github.repository }}-" + target, host["concurrency"]["group"].ToString());
        Assert.Equal("false", host["concurrency"]["cancel-in-progress"].ToString());
        Assert.Equal("max", host["concurrency"]["queue"].ToString());
        var toolkit = host["steps"][1]["with"];
        Assert.Equal("clcdpc/clc-deployment", toolkit["repository"].ToString());
        Assert.Equal((string)config["orchestration"]["sharedRevision"], toolkit["ref"].ToString());
        var operation = host["steps"][2]["env"];
        Assert.Equal(target, operation["CLC_TARGET_ID"].ToString());
        Assert.Equal("${{ inputs.operation }}", operation["CLC_OPERATION"].ToString());
        Assert.Equal("${{ vars.CLC_RUNTIME_ACCOUNT }}", operation["CLC_RUNTIME_ACCOUNT"].ToString());
        Assert.Equal("${{ vars.CLC_HTTPS_BINDINGS }}", operation["CLC_HTTPS_BINDINGS"].ToString());
    }

    [Fact]
    public void BranchAndPullRequestChecksStayOnHostedRunnersWithReadOnlyPermissions()
    {
        var ci = Workflow("ci.yml");
        Assert.Equal(new[] { "pull_request", "push" }, Keys(ci["on"]));
        Assert.Equal(new[] { "**" }, Values(ci["on"]["push"]["branches"]));
        Assert.Equal(new[] { "master" }, Values(ci["on"]["pull_request"]["branches"]));
        Assert.Equal(new[] { "contents" }, Keys(ci["permissions"]));
        Assert.Equal("read", ci["permissions"]["contents"].ToString());
        var job = Assert.Single(((YamlMappingNode)ci["jobs"]).Children).Value;
        Assert.Equal("windows-2022", job["runs-on"].ToString());
        Assert.DoesNotContain("environment", Keys(job));
        Assert.DoesNotContain("permissions", Keys(job));
        Assert.Equal((string)Configuration()["orchestration"]["sharedRevision"],
            job["steps"][1]["with"]["ref"].ToString());
    }
}
