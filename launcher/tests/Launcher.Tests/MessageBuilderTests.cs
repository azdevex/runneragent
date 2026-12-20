using System.Text.Json.Nodes;
using RunnerAgent;
using Xunit;

public class MessageBuilderTests
{
    const string Tasks = """
    {"value":[
     {"id":"d9bafed4-0b18-4f58-968d-86655b4d2ce9","name":"CmdLine","version":{"major":2,"minor":250,"patch":1}},
     {"id":"d9bafed4-0b18-4f58-968d-86655b4d2ce9","name":"CmdLine","version":{"major":2,"minor":283,"patch":0}},
     {"id":"d9bafed4-0b18-4f58-968d-86655b4d2ce9","name":"CmdLine","version":{"major":2,"minor":290,"patch":0,"isTest":true}},
     {"id":"6c731c3c-3c68-459a-a5c9-bde6e6595b5b","name":"Bash","version":{"major":3,"minor":285,"patch":1}}]}
    """;
    static TaskCatalog Catalog() => TaskCatalog.FromJson(Tasks);

    static JsonNode Job(string steps) => JsonNode.Parse("""
    {"planUrl":"https://dev.azure.com/ref12/","projectId":"p1","hubName":"build","planId":"pl1","jobId":"j1","timelineId":"t1",
     "taskInstanceId":"ti1","token":"SECRET-TOKEN","jobName":"Build","displayName":"My build job",
     "vars":{"Build.BuildId":"42","Build.Repository.ID":"r1","Build.Repository.Name":"Proto","Build.SourceBranch":"refs/heads/x"},
     "steps":
    """ + steps + "}")!;

    [Fact]
    public void ResolvesHighestNonTestVersion()
    {
        var r = Catalog().Resolve("CmdLine@2");
        Assert.Equal("2.283.0", r.Version);
        Assert.Equal("d9bafed4-0b18-4f58-968d-86655b4d2ce9", r.Id);
    }

    [Fact]
    public void KeepsOriginalJobNameAndId()
    {
        var m = MessageBuilder.Build(Job("[]"), Catalog(), "col1");
        Assert.Equal("j1", (string?)m["jobId"]);
        Assert.Equal("Build", (string?)m["jobName"]);
        Assert.Equal("My build job", (string?)m["jobDisplayName"]);
        Assert.Equal("col1", (string?)m["variables"]!["system.collectionid"]!["value"]);
    }

    [Fact]
    public void TokenIsASecretVariableAndEndpointCredential()
    {
        var m = MessageBuilder.Build(Job("[]"), Catalog(), "c");
        Assert.True((bool)m["variables"]!["system.accesstoken"]!["isSecret"]!);
        Assert.Equal("SECRET-TOKEN", (string?)m["resources"]!["endpoints"]![0]!["authorization"]!["parameters"]!["AccessToken"]);
    }

    [Fact]
    public void RepositoryResourceAndVariablesComeFromDeliveredVars()
    {
        var m = MessageBuilder.Build(Job("[]"), Catalog(), "c");
        Assert.Equal("Proto", (string?)m["resources"]!["repositories"]![0]!["properties"]!["name"]);
        Assert.Equal("refs/heads/x", (string?)m["resources"]!["repositories"]![0]!["properties"]!["ref"]);
        Assert.Equal("42", (string?)m["variables"]!["build.buildid"]!["value"]);
    }

    [Fact]
    public void StepsGetIdVersionInputsEnvAndDefaults()
    {
        var steps = """[{"task":"CmdLine@2","displayName":"hi","inputs":{"script":"echo 1"},"env":{"A":"b"},"continueOnError":"true","timeoutInMinutes":"3"},{"task":"Bash@3","inputs":{"targetType":"inline","script":"x"}}]""";
        var ids = new Queue<Guid>(new[] { Guid.NewGuid(), Guid.NewGuid() });
        var m = MessageBuilder.Build(Job(steps), Catalog(), "c", ids.Dequeue);
        var s = m["steps"]!.AsArray();
        Assert.Equal(2, s.Count);
        Assert.Equal("2.283.0", (string?)s[0]!["reference"]!["version"]);
        Assert.Equal("hi", (string?)s[0]!["displayName"]);
        Assert.Equal("echo 1", (string?)s[0]!["inputs"]!["script"]);
        Assert.Equal("b", (string?)s[0]!["environment"]!["A"]);
        Assert.True((bool)s[0]!["continueOnError"]!);
        Assert.Equal(3, (int)s[0]!["timeoutInMinutes"]!);
        Assert.Equal("succeeded()", (string?)s[1]!["condition"]);
        Assert.Equal("Bash", (string?)s[1]!["reference"]!["name"]);
        Assert.Equal("3.285.1", (string?)s[1]!["reference"]!["version"]);
    }

    [Fact]
    public void UnsupportedStepKindIsRejectedWithoutQuotingContent()
    {
        var e = Assert.Throws<NotSupportedException>(() => MessageBuilder.Build(Job("""[{"download":"current","secretish":"x"}]"""), Catalog(), "c"));
        Assert.Contains("download", e.Message);
        Assert.DoesNotContain("secretish", e.Message);
    }

    [Fact]
    public void UnknownTaskIsRejected() =>
        Assert.Throws<NotSupportedException>(() => MessageBuilder.Build(Job("""[{"task":"Nope@1"}]"""), Catalog(), "c"));

    [Fact]
    public void WorkerFramesAreInt32TypeInt32LengthUtf16()
    {
        var f = WorkerHost.JobFrame("{\"a\":1}");
        Assert.Equal(1, BitConverter.ToInt32(f, 0));
        Assert.Equal(14, BitConverter.ToInt32(f, 4));
        Assert.Equal("{\"a\":1}", System.Text.Encoding.Unicode.GetString(f, 8, 14));
        Assert.Equal(2, BitConverter.ToInt32(WorkerHost.CancelFrame("j"), 0));
    }

    [Fact]
    public void AgentPathsUsePathApis()
    {
        var dir = AgentCache.AgentDir(Path.Combine("cache", "root"), "5.282.0");
        Assert.Equal(Path.Combine("cache", "root", "agent-5.282.0"), dir);
        Assert.StartsWith(Path.Combine(dir, "bin") + Path.DirectorySeparatorChar, AgentCache.WorkerPath(dir));
        Assert.Contains("5.282.0/pipelines-agent-linux-x64-5.282.0.tar.gz", AgentCache.DownloadUrl("5.282.0", "linux"));
        Assert.Contains("5.282.0/pipelines-agent-win-x64-5.282.0.zip", AgentCache.DownloadUrl("5.282.0", "win"));
        Assert.EndsWith(OperatingSystem.IsWindows() ? ".zip" : OperatingSystem.IsMacOS() ? ".tar.gz" : ".tar.gz", AgentCache.DownloadUrl("5.282.0"));
    }
}
