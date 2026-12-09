using Inventory.Core;
using Inventory.Core.Abstractions;
using Inventory.Data.Services;
using Inventory.Remoting.Smb;
using Microsoft.Extensions.Localization;

namespace Inventory.Server.Services;

public enum PdqProduct { Deploy, Inventory }

/// <summary>
/// Holt die neueste Datenbank-Sicherung von PDQ Deploy oder PDQ Inventory über die Freigabe C$ des PDQ-Servers, mit
/// hinterlegten Zugangsdaten. Die laufende Database.db bleibt unberührt: PDQ hält sie gesperrt, und ein Teil ihres
/// Inhalts steht noch in Nebendateien.
/// </summary>
public sealed class PdqServerSource(IServiceProvider services, CredentialService credentials, IStringLocalizer<SharedResource> L)
{
    public sealed record Fetched(string Path, string FileName, DateTime ModifiedUtc);

    public static bool Supported => OperatingSystem.IsWindows();

    /// <summary>Kopiert die neueste Sicherung in eine temporäre Datei; der Aufrufer löscht sie.</summary>
    public async Task<Fetched> FetchAsync(string host, int credentialId, PdqProduct product, CancellationToken ct = default)
    {
        if (!Supported || services.GetService<SmbServiceTransport>() is not { } smb)
            throw new InvalidOperationException(L["Fetching from the PDQ server needs an Inventory server running on Windows. Upload the file instead."]);
        host = host.Trim().TrimStart('\\');
        // Nur ein Rechnername, kein Pfad: der Rest des Pfads ist fest.
        if (host.Length == 0 || host.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', ' ']) >= 0)
            throw new InvalidOperationException(L["Enter only the name of the PDQ server."]);
        var credential = await credentials.GetAsync(credentialId, ct) ?? throw new InvalidOperationException(L["The chosen credentials no longer exist."]);
        var name = product == PdqProduct.Deploy ? "PDQ Deploy" : "PDQ Inventory";
        var prefix = product == PdqProduct.Deploy ? "PDQDeploy-" : "PDQInventory-";
        var folder = $@"\\{host}\C$\ProgramData\Admin Arsenal\{name}\Backups";
        var target = Path.Combine(Path.GetTempPath(), $"pdq-{Guid.NewGuid():N}.db");

        try
        {
            return await smb.RunAsAsync(new RemoteTarget(host, credential), () =>
            {
                FileInfo[] backups;
                try
                {
                    backups = new DirectoryInfo(folder).GetFiles(prefix + "*");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(L["{0} cannot be read: {1}", folder, e.Message]);
                }
                var newest = backups.Where(f => f.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)).MaxBy(f => f.LastWriteTimeUtc);
                if (newest is null)
                    throw new InvalidOperationException(backups.Length > 0
                        ? L["{0} only contains compressed backups. Switch off \"Compress backups\" in {1} or upload the file.", folder, name]
                        : L["{0} contains no backup of {1}. Create one in {1} (Preferences › Database) or upload the file.", folder, name]);
                newest.CopyTo(target, overwrite: true);
                return new Fetched(target, newest.Name, newest.LastWriteTimeUtc);
            }, ct);
        }
        catch
        {
            PdqDatabaseReader.DeleteCopy(target);
            throw;
        }
    }
}
