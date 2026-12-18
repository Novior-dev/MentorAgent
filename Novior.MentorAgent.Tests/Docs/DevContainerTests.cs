using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Novior.MentorAgent.Tests.Docs;

/// <summary>
/// The development container in <c>.devcontainer/</c> travels with the repository to GitHub, where Codespaces opens
/// it for anyone who asks: the demo on .NET 10, with no key inside. These tests hold it to the repository it opens,
/// that is the SDK of <c>global.json</c>, the demo's port and settings, and the line endings of its script. Nothing
/// here builds the container: that is tried live on GitHub.
/// </summary>
public sealed class DevContainerTests
{
    private static readonly string Folder = Path.Combine(RepoFiles.Root, ".devcontainer");
    private static readonly string ScriptPath = Path.Combine(Folder, "post-create.sh");
    private static readonly string DemoFolder = Path.Combine(RepoFiles.Root, "demo", "MentorAgentDemo");

    // A setting whose name says it holds a secret, and a value that looks like a key whatever it is called: the
    // same rules as DemoRepositoryTests for the demo's settings.
    private static readonly Regex SecretName = new("key|secret|password|token|connectionstring|credential", RegexOptions.IgnoreCase);
    private static readonly Regex SecretValue = new(@"^(sk-|sk_)|^[A-Za-z0-9+/=_\-]{32,}$");
    private static readonly Regex KeyRun = new(@"\bsk-[A-Za-z0-9]|[A-Za-z0-9+/=_\-]{32,}");

    // An SDK version such as 10.0.403: written anywhere but global.json, it would stay behind when global.json moves.
    private static readonly Regex SdkVersion = new(@"\b\d+\.\d+\.\d{3}\b");

    private static JsonElement Definition()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "devcontainer.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return json.RootElement.Clone();
    }

    private static string PinnedSdk()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoFiles.Root, "global.json")));
        return json.RootElement.GetProperty("sdk").GetProperty("version").GetString()!;
    }

    [Fact]
    public void The_image_is_the_dotnet_dev_container_of_the_release_global_json_pins()
    {
        var image = Definition().GetProperty("image").GetString();
        var sdk = PinnedSdk();
        var release = string.Join('.', sdk.Split('.').Take(2));

        image.Should().MatchRegex(@"^mcr\.microsoft\.com/devcontainers/dotnet:\d+-\d+\.\d+-[a-z]+$",
            "the approved image, with its own version and the .NET release written out: never \"latest\", which moves to the next .NET");
        image.Should().Contain($"-{release}-", $"global.json pins the SDK {sdk}, so the container runs .NET {release}");
    }

    [Fact]
    public void The_SDK_is_installed_from_global_json_and_written_nowhere_else()
    {
        var script = File.ReadAllText(ScriptPath);
        script.Should().Contain("global.json").And.Contain("--jsonfile",
            "the installer reads the version from global.json, where the pipeline reads it too");
        script.Should().Contain("https://dot.net/v1/dotnet-install.sh",
            "the official installer, fetched when the container is created rather than copied into the repository");

        var written = Directory.EnumerateFiles(Folder)
            .SelectMany(f => SdkVersion.Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}"));
        written.Should().BeEmpty("global.json is the one place of the SDK version");
    }

    [Fact]
    public void The_container_builds_and_runs_the_demo()
    {
        var definition = Definition();
        definition.GetProperty("postCreateCommand").GetString().Should().Be("bash .devcontainer/post-create.sh",
            "run through bash, the script needs no executable bit, which a commit from Windows does not set");
        File.ReadAllText(ScriptPath).Should().Contain("dotnet build demo/MentorAgentDemo");

        definition.GetProperty("postAttachCommand").GetProperty("demo").GetString()
            .Should().Be("dotnet run --project demo/MentorAgentDemo");
        File.Exists(Path.Combine(DemoFolder, "MentorAgentDemo.csproj")).Should().BeTrue("the container runs the demo");

        foreach (var file in definition.GetProperty("customizations").GetProperty("codespaces").GetProperty("openFiles").EnumerateArray())
            File.Exists(Path.Combine(RepoFiles.Root, file.GetString()!)).Should().BeTrue($"Codespaces opens {file.GetString()}");
    }

    [Fact]
    public void The_demo_listens_on_the_port_the_container_forwards()
    {
        var definition = Definition();
        var port = definition.GetProperty("containerEnv").GetProperty("ASPNETCORE_HTTP_PORTS").GetString()!;
        port.Should().MatchRegex(@"^\d+$", "the .NET images listen on 8080 unless the container says otherwise");

        definition.GetProperty("forwardPorts").EnumerateArray().Select(p => p.GetInt32().ToString()).Should().Contain(port);
        definition.GetProperty("portsAttributes").GetProperty(port).GetProperty("onAutoForward").GetString()
            .Should().Be("openBrowser", "the visitor lands on the demo without looking for it");

        File.Exists(Path.Combine(DemoFolder, "Properties", "launchSettings.json")).Should().BeFalse(
            "a launch profile would give `dotnet run` its own address, away from the forwarded port");
    }

    [Fact]
    public void No_key_is_in_the_container_and_its_secrets_are_settings_the_demo_reads()
    {
        var definition = Definition();
        var demoSettings = DemoSettings();
        demoSettings.Should().Contain("Demo:ApiKey", "this test reads the demo's settings from DemoModel.cs");

        var secrets = definition.GetProperty("secrets").EnumerateObject().ToList();
        secrets.Should().NotBeEmpty();
        foreach (var secret in secrets)
        {
            secret.Value.EnumerateObject().Select(p => p.Name).Should().BeSubsetOf(["description", "documentationUrl"],
                $"{secret.Name} is only declared here: its value is the visitor's, kept in their own GitHub account");
            demoSettings.Should().Contain(secret.Name.Replace("__", ":"),
                $"Codespaces passes {secret.Name} as an environment variable, which the demo must read as a setting");
        }

        var found = new List<string>();
        Walk(definition, "", found);
        found.AddRange(File.ReadAllLines(ScriptPath).Where(l => KeyRun.IsMatch(l)).Select(l => $"post-create.sh: {l.Trim()}"));
        string.Join(Environment.NewLine, found).Should().BeEmpty("the container's files are public on GitHub");
    }

    [Fact]
    public void The_script_is_checked_out_with_LF_line_endings()
    {
        File.ReadAllBytes(ScriptPath).Should().NotContain((byte)'\r',
            "bash on Linux reads a carriage return as part of each command; the *.sh rule of .gitattributes keeps it LF");
        File.ReadAllText(ScriptPath).Should().StartWith("#!/usr/bin/env bash\n");
    }

    // The settings DemoModel reads, as configuration paths: Demo:Provider, Demo:Model, Demo:Endpoint, Demo:ApiKey.
    private static IReadOnlyList<string> DemoSettings()
    {
        var source = File.ReadAllText(Path.Combine(DemoFolder, "DemoModel.cs"));
        var section = Regex.Match(source, @"GetSection\(""(\w+)""\)").Groups[1].Value;
        return [.. Regex.Matches(source, @"section\[""(\w+)""\]").Select(m => $"{section}:{m.Groups[1].Value}")];
    }

    // Every string of the definition except the declared secrets, which the test above reads on their own.
    private static void Walk(JsonElement element, string path, List<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var name = path.Length == 0 ? property.Name : $"{path}:{property.Name}";
                    if (name == "secrets") continue;
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString() ?? "";
                        if (value.Length > 0 && SecretName.IsMatch(property.Name)) found.Add($"devcontainer.json: {name} has a value");
                        else if (SecretValue.IsMatch(value)) found.Add($"devcontainer.json: {name} looks like a key");
                    }
                    else
                    {
                        Walk(property.Value, name, found);
                    }
                }
                break;

            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && SecretValue.IsMatch(item.GetString() ?? ""))
                        found.Add($"devcontainer.json: {path}:{i} looks like a key");
                    Walk(item, $"{path}:{i++}", found);
                }
                break;
        }
    }
}
