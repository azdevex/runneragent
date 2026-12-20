using System.Text.Json.Nodes;
using RunnerAgent;
using Xunit;

public class SecondSliceTests
{
    static TaskCatalog Catalog() => TaskCatalog.FromJson("""{"value":[{"id":"6c731c3c-3c68-459a-a5c9-bde6e6595b5b","name":"Bash","version":{"major":3,"minor":285,"patch":1}},{"id":"e213ff0f-5d5c-4791-802d-52ea3e7be1f1","name":"PowerShell","version":{"major":2,"minor":1,"patch":0}}]}""");

    static JsonNode Job(string extra, string steps) => JsonNode.Parse("""
    {"planUrl":"https://dev.azure.com/org/","projectId":"p1","hubName":"build","planId":"pl1","jobId":"j1","timelineId":"t1",
     "taskInstanceId":"ti1","token":"TOKEN","jobName":"Build","vars":{"Build.Repository.ID":"r1","Build.Repository.Name":"Repo","Build.SourceBranch":"refs/heads/x"},
    """ + extra + "\"steps\":" + steps + "}")!;

    [Fact]
    public void CheckoutSelfBecomesTheCheckoutTask()
    {
        var m = MessageBuilder.Build(Job("", """[{"checkout":"self","fetchDepth":1,"clean":true}]"""), Catalog(), "c");
        var s = m["steps"]![0]!;
        Assert.Equal(MessageBuilder.CheckoutTaskId, (string?)s["reference"]!["id"]);
        Assert.Equal("self", (string?)s["inputs"]!["repository"]);
        Assert.Equal("1", (string?)s["inputs"]!["fetchDepth"]);
        Assert.Equal("true", (string?)s["inputs"]!["clean"]);
    }

    [Fact]
    public void CompiledCheckoutTaskIsAccepted()
    {
        var m = MessageBuilder.Build(Job("", """[{"task":"6d15af64-176c-496d-b583-fd2ae21d4df4@1","inputs":{"repository":"self"}}]"""), Catalog(), "c");
        Assert.Equal("Checkout", (string?)m["steps"]![0]!["reference"]!["name"]);
    }

    [Fact]
    public void OtherRepositoriesAreNotSupported() =>
        Assert.Throws<NotSupportedException>(() => MessageBuilder.Build(Job("", """[{"checkout":"other"}]"""), Catalog(), "c"));

    [Fact]
    public void DeclaredVariablesAndSecretsAreCarriedWithSecretFlag()
    {
        var m = MessageBuilder.Build(Job("""
            "userVars":{"Plain":"a","Gone":"$(Gone)","Rt":"$[ dependencies.x.outputs['a.b'] ]"},"secretVars":{"apiKey":"k"},
            """, "[]"), Catalog(), "c");
        var v = m["variables"]!;
        Assert.Equal("a", (string?)v["plain"]!["value"]);
        Assert.False((bool)v["plain"]!["isSecret"]!);
        Assert.Equal("k", (string?)v["apikey"]!["value"]);
        Assert.True((bool)v["apikey"]!["isSecret"]!);
        Assert.Null(v["gone"]);   // an undefined macro is not delivered
        Assert.Null(v["rt"]);     // an unevaluated runtime expression is not delivered
    }

    [Fact]
    public void InputAliasesAreMappedToInputNames()
    {
        var c = TaskCatalog.FromJson("""{"value":[{"id":"x1","name":"Publish","version":{"major":1,"minor":0,"patch":0},"inputs":[{"name":"path","aliases":["targetPath"]}]}]}""");
        var m = MessageBuilder.Build(Job("", """[{"task":"Publish@1","inputs":{"targetPath":"out"}}]"""), c, "c");
        Assert.Equal("out", (string?)m["steps"]![0]!["inputs"]!["path"]);
    }

    [Fact]
    public void ConditionsAndEnvPassThrough()
    {
        var m = MessageBuilder.Build(Job("", """[{"task":"Bash@3","condition":"failed()","env":{"A":"b"},"inputs":{"script":"x"}}]"""), Catalog(), "c");
        Assert.Equal("failed()", (string?)m["steps"]![0]!["condition"]);
        Assert.Equal("b", (string?)m["steps"]![0]!["environment"]!["A"]);
    }

    [Fact]
    public void RunnerInfoWritesUnknownForMissingValues()
    {
        var text = RunnerInfo.Build(_ => null, "unknown", 0, 0, 0, "");
        Assert.Contains("runner: unknown", text);
        Assert.Contains("region: unknown", text);
        Assert.Contains("memory: unknown", text);
        Assert.DoesNotContain("null", text);
    }

    [Fact]
    public void RunnerInfoNamesTheWorkflowRunAndNoSecrets()
    {
        var env = new Dictionary<string, string> { ["GITHUB_REPOSITORY"] = "o/r", ["GITHUB_RUN_ID"] = "123", ["GITHUB_RUN_ATTEMPT"] = "1", ["RUNNER_NAME"] = "GitHub Actions 7", ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "SECRET" };
        var text = RunnerInfo.Build(k => env.GetValueOrDefault(k), "westus2", 4, 16L << 30, 50L << 30, "Linux");
        Assert.Contains("https://github.com/o/r/actions/runs/123 (attempt 1)", text);
        Assert.Contains("region: westus2", text);
        Assert.Contains("memory: 16.0 GB", text);
        Assert.DoesNotContain("SECRET", text);
    }

    [Fact]
    public void RegionLookupFailsFastAndQuietly()
    {
        using var http = new HttpClient();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = RunnerInfo.Region(http, 800);
        Assert.True(sw.ElapsedMilliseconds < 3000);
        Assert.True(r == "unknown" || r.All(c => char.IsLetterOrDigit(c) || c == '-'));
    }

    [Fact]
    public void RegionLookupAgainstSilentServerTimesOutAndIsUnknown()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); // accepts connections, never answers
        try
        {
            Environment.SetEnvironmentVariable("RUNNERAGENT_METADATA_URL", "http://127.0.0.1:" + ((System.Net.IPEndPoint)l.LocalEndpoint).Port + "/");
            using var http = new HttpClient();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal("unknown", RunnerInfo.Region(http, 1500));
            Assert.InRange(sw.ElapsedMilliseconds, 1000, 2500);
        }
        finally { Environment.SetEnvironmentVariable("RUNNERAGENT_METADATA_URL", null); l.Stop(); }
    }
}

public class SetupInfoTests
{
    [Xunit.Fact]
    public void SetupInfoIsOneRunnerGroup()
    {
        var json = RunnerAgent.RunnerInfo.SetupInfoJson("runner name: r1\nregion: unknown\n");
        var n = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsArray();
        Xunit.Assert.Single(n);
        Xunit.Assert.Equal("Runner", n[0]!["Group"]!.GetValue<string>());
        Xunit.Assert.Contains("runner name: r1", n[0]!["Detail"]!.GetValue<string>());
    }
}
