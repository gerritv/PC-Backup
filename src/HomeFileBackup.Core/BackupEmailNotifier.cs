using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace HomeFileBackup.Core;

/// <summary>Sends mail through the default account in classic Outlook for Windows.</summary>
public sealed class BackupEmailNotifier
{
    public Task SendTestEmailAsync(
        BackupEmailNotification settings,
        CancellationToken cancellationToken = default)
    {
        var subject = string.IsNullOrWhiteSpace(settings.Subject)
            ? "Home File Backup test email" : settings.Subject;
        return SendAsync(settings.Recipients, subject,
            "This is a test message from Home File Backup. Classic Outlook accepted the message for sending.",
            cancellationToken);
    }

    public Task SendRunResultAsync(
        BackupConfiguration configuration,
        string status,
        string backupType,
        string runId,
        string details,
        CancellationToken cancellationToken = default)
    {
        var settings = configuration.EmailNotification;
        if (settings is not { Enabled: true })
            return Task.CompletedTask;

        var prefix = string.IsNullOrWhiteSpace(settings.Subject) ? "Home File Backup report" : settings.Subject;
        var subject = $"{prefix} — {configuration.MachineId}: {status} {backupType}";
        var body = new StringBuilder()
            .AppendLine($"Machine: {configuration.MachineId}")
            .AppendLine($"Result: {status}")
            .AppendLine($"Type: {backupType}")
            .AppendLine($"Run ID: {runId}")
            .AppendLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd h:mm tt zzz}")
            .AppendLine($"Repository: {configuration.RepositoryPath}")
            .AppendLine()
            .AppendLine(details)
            .ToString();
        return SendAsync(settings.Recipients, subject, body, cancellationToken);
    }

    private static async Task SendAsync(
        IReadOnlyCollection<string> recipients,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Outlook email notifications require Windows.");

        var addresses = recipients
            .SelectMany(value => value.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(value => new MailAddress(value).Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (addresses.Length == 0)
            throw new InvalidOperationException("Add at least one valid email recipient in Settings.");

        const int outlookStartupAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await SendOnOutlookSta(addresses, subject, body);
                return;
            }
            catch (COMException exception) when (
                exception.HResult == unchecked((int)0x80080005) && attempt < outlookStartupAttempts)
            {
                // Outlook can briefly reject COM activation while its local server is starting.
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task SendOnOutlookSta(IReadOnlyList<string> addresses, string subject, string body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            object? outlookObject = null;
            object? mailObject = null;
            try
            {
                var outlookType = Type.GetTypeFromProgID("Outlook.Application");
                if (outlookType is null)
                    throw new InvalidOperationException("Classic Outlook is not installed. New Outlook does not support this sending method.");

                dynamic outlook = Activator.CreateInstance(outlookType)
                    ?? throw new InvalidOperationException("Could not start classic Outlook.");
                outlookObject = outlook;
                dynamic mail = outlook.CreateItem(0);
                mailObject = mail;
                mail.To = string.Join("; ", addresses);
                mail.Subject = subject;
                mail.Body = body;
                mail.Send();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
            finally
            {
                ReleaseComObject(mailObject);
                ReleaseComObject(outlookObject);
            }
        })
        {
            IsBackground = true,
            Name = "HomeFileBackup Outlook sender"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }
}
