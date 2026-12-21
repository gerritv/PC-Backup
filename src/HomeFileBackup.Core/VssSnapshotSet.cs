using System.Diagnostics;

namespace HomeFileBackup.Core;

/// <summary>Creates one temporary VSS shadow copy per source volume for a backup run.</summary>
internal sealed class VssSnapshotSet : IAsyncDisposable
{
    private readonly Dictionary<string, (string Id, string Device)> _snapshots = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<VssSnapshotSet> CreateAsync(IEnumerable<SourceDefinition> sources, CancellationToken token)
    {
        var set = new VssSnapshotSet();
        try
        {
            foreach (var volume in sources.Select(s => Path.GetPathRoot(Path.GetFullPath(s.Path))!)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (!volume.StartsWith("\\\\?\\", StringComparison.Ordinal) && !volume.EndsWith("\\", StringComparison.Ordinal))
                    throw new InvalidOperationException($"VSS requires a local volume source: {volume}");
                if (volume.StartsWith("\\\\", StringComparison.Ordinal))
                    throw new InvalidOperationException($"VSS cannot snapshot a network source: {volume}");
                var escaped = volume.Replace("'", "''");
                var script = "$ErrorActionPreference='Stop'; $c=[wmiclass]'root\\cimv2:Win32_ShadowCopy'; " +
                    $"$r=$c.Create('{escaped}','ClientAccessible'); if($r.ReturnValue -ne 0){{throw ('VSS create failed: '+$r.ReturnValue)}}; " +
                    "$s=Get-CimInstance Win32_ShadowCopy -Filter ('ID=\"'+$r.ShadowID+'\"'); " +
                    "if(!$s){throw 'VSS snapshot was created but could not be located'}; Write-Output ($r.ShadowID+'|'+$s.DeviceObject)";
                var output = await RunPowerShellAsync(script, token);
                var parts = output.Trim().Split('|', 2);
                if (parts.Length != 2 || !parts[1].StartsWith("\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"VSS returned an invalid shadow device for {volume}: {output}");
                set._snapshots.Add(volume, (parts[0], parts[1]));
            }
            return set;
        }
        catch
        {
            await set.DisposeAsync();
            throw;
        }
    }

    public BackupConfiguration MapSources(BackupConfiguration configuration) => configuration with
    {
        Sources = configuration.Sources.Select(source =>
        {
            var full = Path.GetFullPath(source.Path);
            var volume = Path.GetPathRoot(full)!;
            var snapshot = _snapshots[volume].Device;
            var relative = full[volume.Length..].TrimStart('\\');
            return source with { Path = Path.Combine(snapshot, relative) };
        }).ToList()
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var (id, _) in _snapshots.Values)
        {
            try { await RunPowerShellAsync($"$s=Get-CimInstance Win32_ShadowCopy -Filter 'ID=\"{id}\"'; if($s){{$s | Remove-CimInstance}}", CancellationToken.None); }
            catch { /* A failed delete is reported in the run's outer error path only when creation fails. */ }
        }
    }

    private static async Task<string> RunPowerShellAsync(string script, CancellationToken token)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var process = new Process { StartInfo = new ProcessStartInfo("powershell.exe", $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"VSS operation failed. Run the backup application as Administrator and check that Volume Shadow Copy is available. {error.Trim()}");
        return output;
    }
}
