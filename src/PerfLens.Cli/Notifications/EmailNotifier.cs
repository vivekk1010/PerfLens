using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using PerfLens.Cli.Infrastructure;
using PerfLens.Cli.Pipeline;
using PerfLens.Core.Configuration;
using PerfLens.Core.Results;
using PerfLens.Reporting;

namespace PerfLens.Cli.Notifications;

/// <summary>A message ready to send: recipients, subject, HTML body and attachment paths.</summary>
public sealed record EmailMessage(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string HtmlBody, IReadOnlyList<string> Attachments);

/// <summary>Sends the run-summary email after a run. A failure to send never changes the run's exit code.</summary>
public static class EmailNotifier
{
    private static readonly TimeSpan OutlookTimeout = TimeSpan.FromMinutes(2);

    public static bool ShouldSend(EmailConfig email, RunResult run) => email.Enabled && email.When switch
    {
        NotifyWhen.OnFailure => run.Analysis?.Passed != true,
        NotifyWhen.OnSuccess => run.Analysis?.Passed == true,
        _ => true,
    };

    /// <summary>"a@x.com; b@y.com" and list entries → distinct addresses.</summary>
    public static List<string> SplitAddresses(IEnumerable<string>? entries) =>
        (entries ?? [])
            .SelectMany(e => (e ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static async Task SendAsync(EmailConfig email, PipelineResult result, ConsoleProgressReporter progress, CancellationToken ct)
    {
        var to = SplitAddresses(email.To);
        if (to.Count == 0)
        {
            progress.Warn("notify.email is enabled but has no recipients (set notify.email.to or PERFLENS_EMAIL_TO); no email sent.");
            return;
        }
        try
        {
            var (attachments, omitted) = CollectAttachments(email, result);
            var message = new EmailMessage(
                to, SplitAddresses(email.Cc),
                EmailReportBuilder.Subject(result.Run, email.SubjectPrefix),
                EmailReportBuilder.Html(result.Run, result.OutputDirectory, attachments.Select(Path.GetFileName).ToList()!, omitted),
                attachments);

            var transport = ResolveTransport(email);
            progress.Info($"Emailing the run report to {string.Join("; ", to)} via {transport}{(email.Draft && transport == EmailTransport.Outlook ? " (draft)" : "")}");
            var outcome = transport switch
            {
                EmailTransport.Outlook => await SendWithOutlookAsync(message, email.Draft, result.OutputDirectory, ct),
                EmailTransport.Smtp => await SendWithSmtpAsync(message, email, ct),
                _ => throw new InvalidOperationException("No email transport available: Outlook desktop was not found and notify.email.smtp.host is not set."),
            };
            progress.Success(outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            progress.Warn($"Could not send the report email: {ex.Message}");
        }
    }

    internal static EmailTransport ResolveTransport(EmailConfig email)
    {
        if (email.Transport != EmailTransport.Auto) return email.Transport;
        if (OutlookAvailable()) return EmailTransport.Outlook;
        return string.IsNullOrWhiteSpace(email.Smtp?.Host) ? EmailTransport.Auto : EmailTransport.Smtp;
    }

    /// <summary>The selected report files plus an optional zip, keeping the total under maxAttachmentMb.</summary>
    internal static (List<string> Attachments, List<string> Omitted) CollectAttachments(EmailConfig email, PipelineResult result)
    {
        var wanted = email.Attach.Select(a => a.ToLowerInvariant()).ToHashSet();
        var candidates = result.Files.Where(f => wanted.Contains(FormatOf(f))).ToList();
        if (email.AttachZip) candidates.Add(ZipOutput(result.OutputDirectory));

        long limit = (long)(email.MaxAttachmentMb * 1024 * 1024), used = 0;
        var attachments = new List<string>();
        var omitted = new List<string>();
        foreach (var file in candidates.Where(File.Exists))
        {
            var size = new FileInfo(file).Length;
            if (used + size > limit) { omitted.Add(Path.GetFileName(file)); continue; }
            used += size;
            attachments.Add(file);
        }
        return (attachments, omitted);
    }

    private static string FormatOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "html",
        ".md" => "md",
        ".json" => "json",
        ".csv" => "csv",
        _ => "",
    };

    /// <summary>Zips the output folder without traces (they hold session data) or earlier zips.</summary>
    private static string ZipOutput(string outputDirectory)
    {
        var zip = Path.Combine(outputDirectory, "perflens-report.zip");
        if (File.Exists(zip)) File.Delete(zip);
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(outputDirectory, file).Replace('\\', '/');
            if (rel.StartsWith("traces/", StringComparison.Ordinal) || rel.StartsWith(".email/", StringComparison.Ordinal) ||
                rel.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            archive.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
        }
        return zip;
    }

    // ---------------- SMTP ----------------

    private static async Task<string> SendWithSmtpAsync(EmailMessage message, EmailConfig email, CancellationToken ct)
    {
        var smtp = email.Smtp;
        if (string.IsNullOrWhiteSpace(smtp.Host)) throw new InvalidOperationException("notify.email.smtp.host is not set.");
        if (string.IsNullOrWhiteSpace(email.From)) throw new InvalidOperationException("notify.email.from is required for SMTP.");

        using var mail = new MailMessage { From = new MailAddress(email.From), Subject = message.Subject, Body = message.HtmlBody, IsBodyHtml = true, BodyEncoding = Encoding.UTF8 };
        foreach (var t in message.To) mail.To.Add(t);
        foreach (var c in message.Cc) mail.CC.Add(c);
        foreach (var a in message.Attachments) mail.Attachments.Add(new Attachment(a));

        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.EnableSsl, Timeout = smtp.TimeoutMs, DeliveryMethod = SmtpDeliveryMethod.Network };
        if (!string.IsNullOrWhiteSpace(smtp.Username)) client.Credentials = new NetworkCredential(smtp.Username, smtp.Password ?? "");
        await client.SendMailAsync(mail, ct);
        return $"Report emailed via SMTP {smtp.Host}:{smtp.Port}.";
    }

    // ---------------- Outlook (COM through Windows PowerShell; works natively and from WSL) ----------------

    internal const string OutlookScript = """
        param([Parameter(Mandatory = $true)][string]$Spec)
        $ErrorActionPreference = 'Stop'
        $s = Get-Content -Raw -LiteralPath $Spec -Encoding UTF8 | ConvertFrom-Json
        try { $outlook = New-Object -ComObject Outlook.Application }
        catch { [Console]::Error.WriteLine("Outlook desktop is not available: $($_.Exception.Message)"); exit 2 }
        $m = $outlook.CreateItem(0)
        $m.To = $s.to
        if ($s.cc) { $m.CC = $s.cc }
        $m.Subject = $s.subject
        $m.HTMLBody = Get-Content -Raw -LiteralPath $s.body -Encoding UTF8
        foreach ($a in $s.attachments) { [void]$m.Attachments.Add([string]$a) }
        if ($s.draft) { $m.Display(); Write-Output 'draft' } else { $m.Send(); Write-Output 'sent' }
        """;

    private static bool IsWsl() =>
        OperatingSystem.IsLinux() &&
        (Environment.GetEnvironmentVariable("WSL_DISTRO_NAME") is not null || File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop"));

    private static string? PowerShellPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(p) ? p : "powershell.exe";
        }
        if (IsWsl())
        {
            const string p = "/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe";
            return File.Exists(p) ? p : null;
        }
        return null;
    }

    internal static bool OutlookAvailable() => PowerShellPath() is not null;

    private static async Task<string> SendWithOutlookAsync(EmailMessage message, bool draft, string outputDirectory, CancellationToken ct)
    {
        var powershell = PowerShellPath() ?? throw new InvalidOperationException("Outlook transport needs Windows or WSL with Windows PowerShell.");
        var work = Path.Combine(outputDirectory, ".email");
        Directory.CreateDirectory(work);
        var script = Path.Combine(work, "send-outlook.ps1");
        var body = Path.Combine(work, "body.html");
        var spec = Path.Combine(work, "message.json");
        // Windows PowerShell 5.1 reads BOM-less files as ANSI: write UTF-8 with BOM.
        var utf8Bom = new UTF8Encoding(true);
        await File.WriteAllTextAsync(script, OutlookScript, utf8Bom, ct);
        await File.WriteAllTextAsync(body, message.HtmlBody, utf8Bom, ct);

        var attachments = new List<string>();
        foreach (var a in message.Attachments) attachments.Add(await WindowsPathAsync(a, ct));
        var json = JsonSerializer.Serialize(new
        {
            to = string.Join("; ", message.To),
            cc = string.Join("; ", message.Cc),
            subject = message.Subject,
            body = await WindowsPathAsync(body, ct),
            attachments,
            draft,
        });
        await File.WriteAllTextAsync(spec, json, utf8Bom, ct);

        var (exit, stdout, stderr) = await RunAsync(powershell,
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", await WindowsPathAsync(script, ct), "-Spec", await WindowsPathAsync(spec, ct)],
            OutlookTimeout, ct);
        if (exit != 0)
            throw new InvalidOperationException($"Outlook send failed (exit {exit}): {FirstLine(stderr) ?? FirstLine(stdout) ?? "no output"}");

        TryDelete(work);
        return stdout.Contains("draft", StringComparison.OrdinalIgnoreCase)
            ? "Outlook draft opened; review it and click Send."
            : $"Report emailed via Outlook to {string.Join("; ", message.To)}.";
    }

    /// <summary>Windows-style path for a file (wslpath -w under WSL; unchanged on Windows).</summary>
    private static async Task<string> WindowsPathAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        if (!IsWsl()) return full;
        var (exit, stdout, _) = await RunAsync("wslpath", ["-w", full], TimeSpan.FromSeconds(10), ct);
        return exit == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : full;
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await process.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish within {timeout.TotalSeconds:F0} s (is an Outlook dialog waiting?).");
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static void TryDelete(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
