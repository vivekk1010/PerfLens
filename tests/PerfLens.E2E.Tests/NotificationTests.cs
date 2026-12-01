using PerfLens.Cli.Infrastructure;
using PerfLens.Cli.Notifications;
using PerfLens.Cli.Pipeline;
using PerfLens.Core.Configuration;
using PerfLens.Core.Results;

namespace PerfLens.E2E.Tests;

public sealed class NotificationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("perflens-notify-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Env_file_parsing_handles_comments_quotes_and_export()
    {
        var parsed = EnvFile.Parse([
            "# comment", "", "export PERFLENS_EMAIL_TO=a@example.com; b@example.com", "TARGET_USER = \"ADP CSR\"",
            "QUOTED='x=y'", "bad line", "=novalue", "WITH-DASH=1",
        ]).ToDictionary(p => p.Key, p => p.Value);

        Assert.Equal("a@example.com; b@example.com", parsed["PERFLENS_EMAIL_TO"]);
        Assert.Equal("ADP CSR", parsed["TARGET_USER"]);
        Assert.Equal("x=y", parsed["QUOTED"]);
        Assert.Equal(3, parsed.Count);
    }

    [Fact]
    public void Env_file_next_to_config_is_loaded_without_overriding_existing_variables()
    {
        var name = "PERFLENS_TEST_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var keep = name + "_KEEP";
        Environment.SetEnvironmentVariable(keep, "from-shell");
        try
        {
            File.WriteAllLines(Path.Combine(_dir, EnvFile.DefaultName), [$"{name}=from-file", $"{keep}=from-file"]);
            var config = Path.Combine(_dir, "perflens.yaml");

            var loaded = EnvFile.LoadForConfig(config, []);

            Assert.Equal([name], loaded);
            Assert.Equal("from-file", Environment.GetEnvironmentVariable(name));
            Assert.Equal("from-shell", Environment.GetEnvironmentVariable(keep));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(keep, null);
        }
    }

    [Fact]
    public void Missing_env_file_is_a_usage_error()
    {
        Assert.Throws<UsageException>(() => EnvFile.LoadForConfig(null, [Path.Combine(_dir, "nope.env")]));
    }

    [Theory]
    [InlineData(NotifyWhen.Always, true, true)]
    [InlineData(NotifyWhen.Always, false, true)]
    [InlineData(NotifyWhen.OnFailure, true, false)]
    [InlineData(NotifyWhen.OnFailure, false, true)]
    [InlineData(NotifyWhen.OnSuccess, true, true)]
    [InlineData(NotifyWhen.OnSuccess, false, false)]
    public void Should_send_follows_when(NotifyWhen when, bool passed, bool expected)
    {
        var run = new RunResult { Analysis = new AnalysisResult { Passed = passed } };
        Assert.Equal(expected, EmailNotifier.ShouldSend(new EmailConfig { Enabled = true, When = when }, run));
        Assert.False(EmailNotifier.ShouldSend(new EmailConfig { Enabled = false, When = when }, run));
    }

    [Fact]
    public void Addresses_are_split_trimmed_and_deduplicated()
    {
        Assert.Equal(["a@x.com", "b@y.com", "c@z.com"], EmailNotifier.SplitAddresses(["a@x.com; b@y.com", " A@X.com ,c@z.com", ""]));
    }

    [Fact]
    public void Attachments_follow_formats_and_size_limit_and_zip_skips_traces()
    {
        string Write(string rel, int bytes)
        {
            var path = Path.Combine(_dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }
        var html = Write("report.html", 600_000);
        var md = Write("summary.md", 1_000);
        var json = Write("results.json", 1_000);
        Write("traces/page-1.zip", 5_000);
        Write("screenshots/home.png", 2_000);
        var result = new PipelineResult { Run = new RunResult(), OutputDirectory = _dir, Files = [html, md, json] };

        var (attached, omitted) = EmailNotifier.CollectAttachments(
            new EmailConfig { Attach = ["md", "html"], AttachZip = true, MaxAttachmentMb = 0.5 }, result);

        Assert.Contains(md, attached);
        Assert.DoesNotContain(json, attached);
        Assert.Contains("report.html", omitted);
        var zip = Assert.Single(attached, a => a.EndsWith(".zip"));
        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        var entries = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("screenshots/home.png", entries);
        Assert.DoesNotContain(entries, e => e.StartsWith("traces/"));
    }

    [Fact]
    public void Email_cli_options_enable_override_and_disable()
    {
        var config = new PerfLensConfig();
        RunCommandsAccess.Apply(config, ["--email-to", "x@y.com;z@y.com", "--email-draft"]);
        Assert.True(config.Notify.Email.Enabled);
        Assert.True(config.Notify.Email.Draft);
        Assert.Equal(["x@y.com;z@y.com"], config.Notify.Email.To);

        RunCommandsAccess.Apply(config, ["--no-email"]);
        Assert.False(config.Notify.Email.Enabled);
    }
}

internal static class RunCommandsAccess
{
    public static void Apply(PerfLensConfig config, string[] args)
    {
        var a = ParsedArgs.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "email-to" });
        PerfLens.Cli.Commands.RunCommands.ApplyEmailOptions(config, a);
    }
}
