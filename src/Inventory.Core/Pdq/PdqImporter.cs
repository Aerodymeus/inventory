using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Inventory.Contracts;
using Inventory.Core.Model;

namespace Inventory.Core.Pdq;

/// <summary>Ein PDQ-Deploy-Paket, übersetzt in ein Inventory-Paket (noch nicht gespeichert).</summary>
public sealed class PdqImportItem
{
    /// <summary>PackageId aus der PDQ-Datenbank; der XML-Export kennt keine.</summary>
    public long? PdqId { get; init; }
    /// <summary>Vollständiger PDQ-Pfad, z. B. Packages\Ordner\Name.</summary>
    public required string Path { get; init; }
    /// <summary>Ordner ohne Wurzel und Paketname, z. B. Ordner\Unterordner; leer = oberste Ebene.</summary>
    public required string Folder { get; init; }
    /// <summary>Stammt aus der PDQ-Paketbibliothek.</summary>
    public bool Library { get; init; }
    public required Package Package { get; init; }
    public List<PdqNestedReference> Nested { get; } = [];
    public List<string> Warnings { get; } = [];
}

/// <summary>Schritt <see cref="StepIndex"/> führt ein anderes PDQ-Paket aus; <see cref="Target"/> ist nach dem Auflösen gesetzt.</summary>
public sealed class PdqNestedReference
{
    public int StepIndex { get; init; }
    public long? PackageId { get; init; }
    public required string Path { get; init; }
    public PdqImportItem? Target { get; set; }
}

/// <summary>Liest PDQ-Pakete im Aufbau des XML-Exports; der Datenbank-Leser erzeugt denselben Aufbau.</summary>
public static class PdqImporter
{
    public const string RepositoryVariable = "$(Repository)";

    /// <summary>Die Package-Elemente eines XML-Exports (Datei-Export oder PDQDeploy ExportPackages).</summary>
    public static List<XElement> ReadXml(Stream xml)
    {
        var root = XDocument.Load(xml).Root ?? throw new InvalidDataException("Leere Datei.");
        if (root.Name.LocalName != "AdminArsenal.Export" || (string?)root.Attribute("Code") != "PDQDeploy")
            throw new InvalidDataException("Keine Exportdatei von PDQ Deploy.");
        return root.Descendants("Package").ToList();
    }

    /// <summary>Übersetzt die Pakete und löst verschachtelte Pakete untereinander auf.</summary>
    /// <param name="repository">Wert von $(Repository), z. B. \\server\Repository; null = unbekannt.</param>
    public static List<PdqImportItem> Map(IEnumerable<XElement> packages, string? repository)
    {
        var items = packages.Select(p => MapPackage(p, repository?.TrimEnd('\\'))).ToList();
        Resolve(items);
        return items;
    }

    private static void Resolve(List<PdqImportItem> items)
    {
        var byId = items.Where(i => i.PdqId is not null).ToDictionary(i => i.PdqId!.Value);
        var byPath = items.GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            foreach (var nested in item.Nested)
            {
                if (nested.PackageId is { } id && byId.TryGetValue(id, out var target))
                    nested.Target = target;
                else if (byPath.TryGetValue(nested.Path, out var candidates) && candidates.Count == 1)
                    nested.Target = candidates[0];
                else
                    item.Warnings.Add(candidates is { Count: > 1 }
                        ? $"Verschachteltes Paket \"{nested.Path}\" ist mehrdeutig; der Schritt entfällt."
                        : $"Verschachteltes Paket \"{nested.Path}\" fehlt; der Schritt entfällt.");
            }
    }

    private static PdqImportItem MapPackage(XElement p, string? repository)
    {
        var path = V(p, "Path") ?? V(p, "Name") ?? "";
        var segments = path.Split('\\');
        var definition = p.Element("PackageDefinition") ?? new XElement("PackageDefinition");
        var item = new PdqImportItem
        {
            PdqId = long.TryParse(V(p, "PackageId"), out var id) ? id : null,
            Path = path,
            Folder = segments.Length > 2 ? string.Join('\\', segments[1..^1]) : "",
            Library = V(p, "LibraryPackageId") is not null,
            Package = new Package
            {
                Name = V(p, "Name") ?? segments[^1],
                Version = V(p, "Version"),
                Description = V(p, "Description"),
            },
        };
        var context = new Context(item.Warnings, repository, V(definition, "RunAs"),
            B(definition, "UseCustomTimeout") && int.TryParse(V(definition, "Timeout"), out var minutes) ? minutes * 60 : null);
        var packageConditions = definition.Element("Conditions")?.Elements("PackageStepCondition").ToList() ?? [];

        var steps = definition.Element("Steps")?.Elements() ?? [];
        // PDQ führt Nachschritte zuletzt aus, auch nach einem Fehler; hier stehen sie nur am Ende.
        foreach (var s in steps.Where(s => !B(s, "IsPostStep")).Concat(steps.Where(s => B(s, "IsPostStep"))))
        {
            var type = V(s, "TypeName") ?? s.Name.LocalName.Replace("Step", "");
            var title = V(s, "Title") ?? type;
            if (V(s, "IsEnabled") is "false" or "0")
                continue;
            if (B(s, "IsPostStep"))
                item.Warnings.Add($"\"{title}\": Nachschritt läuft nur am Ende, nicht nach einem Fehler.");

            var step = MapStep(s, type, title, context);
            if (step is null)
                continue;
            step.Name = title;
            step.RunAs = RunAs(V(s, "RunAs") ?? context.RunAs, title, context, step.RunAs);
            if (context.TimeoutSeconds is { } timeout)
                step.TimeoutSeconds = timeout;
            switch (V(s, "ErrorMode"))
            {
                case "Continue": step.ContinueOnError = true; break;
                case "StopDeploymentSuccess": item.Warnings.Add($"\"{title}\": \"Bei Fehler mit Erfolg beenden\" gibt es nicht; ein Fehler bricht ab."); break;
            }
            step.Conditions = Conditions(packageConditions, s.Element("Conditions")?.Elements("PackageStepCondition") ?? [], title, context);

            if (type == "NestedPackage")
                item.Nested.Add(new PdqNestedReference
                {
                    StepIndex = item.Package.Steps.Count,
                    PackageId = long.TryParse(V(s, "TargetPackageId") ?? V(s, "PackageId"), out var target) ? target : null,
                    Path = V(s, "TargetPackagePath") ?? V(s, "Path") ?? "",
                });
            item.Package.Steps.Add(new PackageStep { Order = item.Package.Steps.Count, Definition = step });
        }
        return item;
    }

    private sealed record Context(List<string> Warnings, string? Repository, string? RunAs, int? TimeoutSeconds)
    {
        public string Expand(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            if (text.Contains(RepositoryVariable, StringComparison.OrdinalIgnoreCase))
            {
                if (Repository is null)
                    Warn($"{RepositoryVariable} ist nicht angegeben: \"{text}\"");
                else
                    text = text.Replace(RepositoryVariable, Repository, StringComparison.OrdinalIgnoreCase);
            }
            foreach (Match variable in Regex.Matches(text, @"\$\([A-Za-z][A-Za-z0-9]*\)"))
                Warn($"Variable {variable.Value} wird nicht ersetzt.");
            return text;
        }

        public void Warn(string warning)
        {
            if (!Warnings.Contains(warning))
                Warnings.Add(warning);
        }
    }

    private static JobStep? MapStep(XElement s, string type, string title, Context c)
    {
        switch (type)
        {
            case "Install":
            {
                var command = c.Expand(V(s, "CustomCommandLine"));
                if (command.Length == 0)
                    command = InstallCommand(c.Expand(V(s, "FileName")), c.Expand(V(s, "Parameters")), V(s, "MsiOperation") == "Uninstall", title, c);
                return new JobStep { Type = StepType.Command, Script = CopyFilesCommand(s, c) + command, SuccessCodes = Codes(V(s, "SuccessCodes")) };
            }
            case "Command":
                var script = c.Expand(V(s, "Command")).Trim();
                return script.Contains('\n')
                    ? new JobStep { Type = StepType.PowerShell, Script = CopyFilesPowerShell(s, c) + BatchWrapper(script), SuccessCodes = Codes(V(s, "SuccessCodes")) }
                    : new JobStep { Type = StepType.Command, Script = CopyFilesCommand(s, c) + script, SuccessCodes = Codes(V(s, "SuccessCodes")) };
            case "PowerShell":
                if (!string.IsNullOrWhiteSpace(V(s, "CustomCommandLine")))
                    c.Warn($"\"{title}\": eigene PowerShell-Befehlszeile wird ignoriert.");
                return new JobStep { Type = StepType.PowerShell, Script = CopyFilesPowerShell(s, c) + c.Expand(V(s, "Script")), SuccessCodes = Codes(V(s, "SuccessCodes")) };
            case "FileCopy":
                return FileCopy(s, title, c);
            case "Sleep":
                return new JobStep { Type = StepType.Sleep, Seconds = int.TryParse(V(s, "Seconds"), out var seconds) ? seconds : 0 };
            case "Reboot":
                if (B(s, "ShutdownOnly"))
                    c.Warn($"\"{title}\": Herunterfahren statt Neustart gibt es nicht; der Rechner startet neu.");
                return new JobStep { Type = StepType.Reboot, Script = V(s, "Message") ?? "" };
            case "Message":
            {
                var wait = B(s, "WaitForUser") ? " /W" : "";
                var time = int.TryParse(V(s, "ShowForSeconds"), out var show) && show > 0 ? $" /TIME:{show}" : "";
                c.Warn($"\"{title}\": Meldung über msg.exe; das gibt es nicht in Windows Home.");
                return new JobStep { Type = StepType.PowerShell, Script = $"msg.exe *{time}{wait} {Quote(V(s, "Message") ?? "")}", RunAs = StepRunAs.System };
            }
            case "NestedPackage":
                return new JobStep { Type = StepType.Command };
            default:
                c.Warn($"\"{title}\": Schritttyp {type} wird nicht unterstützt und entfällt.");
                return null;
        }
    }

    /// <summary>Startet den Installer direkt aus dem Repository bzw. von der Freigabe; das Computerkonto braucht dort Leserechte.</summary>
    private static string InstallCommand(string file, string parameters, bool uninstall, string title, Context c)
    {
        var extra = string.IsNullOrWhiteSpace(parameters) ? "" : " " + parameters.Trim();
        var quoted = $"\"{file}\"";
        switch (System.IO.Path.GetExtension(file).ToLowerInvariant())
        {
            case ".msi": return $"msiexec.exe /{(uninstall ? "x" : "i")} {quoted} /qn /norestart{extra}";
            case ".msp": return $"msiexec.exe /p {quoted} /qn /norestart{extra}";
            case ".msu": return $"wusa.exe {quoted} /quiet /norestart{extra}";
            case ".bat" or ".cmd": return $"call {quoted}{extra}";
            case ".ps1": return $"powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {quoted}{extra}";
            case ".reg": return $"reg.exe import {quoted}";
            case ".vbs": return $"cscript.exe //NoLogo {quoted}{extra}";
            case ".appx" or ".appxbundle" or ".msix" or ".msixbundle":
                c.Warn($"\"{title}\": App-Paket wird für alle Benutzer bereitgestellt (Add-AppxProvisionedPackage).");
                return $"powershell.exe -NoLogo -NoProfile -NonInteractive -Command \"Add-AppxProvisionedPackage -Online -PackagePath '{file.Replace("'", "''")}' -SkipLicense\"";
            default: return quoted + extra;
        }
    }

    /// <summary>PDQ führt mehrzeilige Befehle als Batchdatei aus; cmd /c nimmt nur eine Zeile, daher schreibt PowerShell die Datei.</summary>
    internal static string BatchWrapper(string batch) =>
        "$batch = Join-Path $env:TEMP ('pdq-' + [guid]::NewGuid() + '.cmd')\r\n"
        + "[IO.File]::WriteAllText($batch, @'\r\n" + batch.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n'@, [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage))\r\n"
        + "try { & cmd.exe /d /c \"`\"$batch`\"\"; exit $LASTEXITCODE } finally { Remove-Item -LiteralPath $batch -ErrorAction SilentlyContinue }";

    private static IEnumerable<string> Files(XElement s, Context c) =>
        (V(s, "Files") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c.Expand);

    /// <summary>PDQ legt zusätzliche Dateien in das Arbeitsverzeichnis; hier kopiert der Schritt sie selbst dorthin.</summary>
    private static string CopyFilesCommand(XElement s, Context c) =>
        string.Concat(Files(s, c).Select(f => $"copy /y \"{f}\" . >nul && "));

    private static string CopyFilesPowerShell(XElement s, Context c) =>
        string.Concat(Files(s, c).Select(f => $"Copy-Item -LiteralPath {Quote(f)} -Destination . -Force\r\n"));

    private static JobStep FileCopy(XElement s, string title, Context c)
    {
        var source = c.Expand(V(s, "Source")).TrimEnd('\\');
        var target = c.Expand(V(s, "Target"));
        if (!B(s, "AllowOverwrite"))
            c.Warn($"\"{title}\": vorhandene Dateien werden überschrieben.");
        if (V(s, "Mode") != "Folder")
            return new JobStep { Type = StepType.FileCopy, SourcePath = source, Destination = target.TrimEnd('\\') + "\\" };
        if (B(s, "CopyAllFiles") && B(s, "IncludeSubFolders"))
            return new JobStep { Type = StepType.FileCopy, SourcePath = source, Destination = target };

        // Muster oder ohne Unterordner kann FileCopy nicht; Copy-Item kann beides.
        var patterns = B(s, "CopyAllFiles") ? ["*"]
            : (V(s, "FilePatternsText") ?? V(s, "FilePatterns") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new JobStep
        {
            Type = StepType.PowerShell,
            Script = $"New-Item -ItemType Directory -Force -Path {Quote(target)} | Out-Null\r\n"
                + $"Copy-Item -Path {Quote(source + "\\*")} -Include {string.Join(",", patterns.Select(Quote))} -Destination {Quote(target)} -Force{(B(s, "IncludeSubFolders") ? " -Recurse" : "")}",
        };
    }

    private static StepRunAs RunAs(string? runAs, string title, Context c, StepRunAs fallback)
    {
        switch (runAs)
        {
            case "LoggedOnUser": return StepRunAs.LoggedOnUser;
            case "Admin" or "AdminOnDesktop":
                c.Warn($"\"{title}\": lief in PDQ als Deploy-Benutzer; hier als System. Bei Bedarf Zugangsdaten am Schritt hinterlegen.");
                return StepRunAs.System;
            case "LocalSystem": return StepRunAs.System;
            default: return fallback;
        }
    }

    private static readonly (string Name, string Version, bool Server)[] OsVersions =
    [
        ("WindowsVista", "6.0", false), ("Server2008", "6.0", true),
        ("Windows7", "6.1", false), ("Server2008R2", "6.1", true),
        ("Windows8", "6.2", false), ("Server2012", "6.2", true),
        ("Windows81", "6.3", false), ("Server2012R2", "6.3", true),
        ("Windows10", "10.0", false), ("Server2016", "10.0.14393", true), ("Server2019", "10.0.17763", true),
        ("Server2022", "10.0.20348", true), ("Windows11", "10.0.22000", false), ("Server2025", "10.0.26100", true),
    ];

    private static StepConditions? Conditions(IEnumerable<XElement> package, IEnumerable<XElement> step, string title, Context c)
    {
        var fromPackage = new StepConditions();
        foreach (var condition in package)
            Apply(fromPackage, condition, title, c);
        var result = new StepConditions();
        foreach (var condition in step)
            Apply(result, condition, title, c);

        // Paketweite Bedingungen gelten zusätzlich; nennen beide dasselbe, gilt die des Schritts.
        foreach (var property in typeof(StepConditions).GetProperties().Where(p => p.CanWrite))
        {
            var outer = property.GetValue(fromPackage);
            if (outer is null)
                continue;
            var inner = property.GetValue(result);
            if (inner is null)
                property.SetValue(result, outer);
            else if (!Equals(inner, outer))
                c.Warn($"\"{title}\": Bedingung {property.Name} steht am Paket und am Schritt; die des Schritts gilt.");
        }
        return result.IsEmpty ? null : result;
    }

    private static void Apply(StepConditions target, XElement condition, string title, Context c)
    {
        switch (V(condition, "TypeName"))
        {
            case "OperatingSystem":
                target.Architecture = V(condition, "Architecture") switch { "Bits64" => "x64", "Bits32" => "x86", _ => null };
                var names = (V(condition, "Version") ?? "All").Split(',', StringSplitOptions.TrimEntries);
                if (names.Any(n => n is "All" or ""))
                    break;
                // shortcut: nur ein Versionsbereich; Client und Server teilen sich Versionsnummern und lassen sich nicht trennen.
                var selected = OsVersions.Where(o => names.Contains(o.Name)).ToList();
                var range = selected.Any(o => !o.Server) ? OsVersions.Where(o => !o.Server).ToList() : OsVersions.Where(o => o.Server).ToList();
                var chosen = range.Where(o => names.Contains(o.Name)).ToList();
                if (chosen.Count > 0)
                {
                    target.MinOsVersion = chosen[0].Version == "6.0" ? null : chosen[0].Version;
                    target.BelowOsVersion = range.SkipWhile(o => o != chosen[^1]).Skip(1).Select(o => o.Version).FirstOrDefault();
                }
                c.Warn($"\"{title}\": Betriebssysteme \"{string.Join(", ", names)}\" als Versionsbereich übernommen; Client und Server werden nicht unterschieden.");
                break;
            case "LoggedOnUser":
                switch (V(condition, "IsUserLoggedOn"))
                {
                    case "AlwaysRun" or null: break;
                    case "LoggedOnUser": target.UserLoggedOn = true; break;
                    case var other: c.Warn($"\"{title}\": Bedingung angemeldeter Benutzer \"{other}\" entfällt."); break;
                }
                break;
            case "Collection":
                if (V(condition, "ConditionMode") is not ("None" or null))
                    c.Warn($"\"{title}\": Bedingung PDQ-Inventory-Sammlung \"{V(condition, "InventoryCollectionName")}\" entfällt.");
                break;
            case "Registry":
                var mode = V(condition, "ConditionMode");
                if (mode is "None" or null)
                    break;
                var key = Regex.Replace(V(condition, "Key") ?? "", @"^(Computer\\)?HKEY_[A-Z_]+\\", "", RegexOptions.IgnoreCase);
                var hive = V(condition, "Hive") switch { "HKEY_CURRENT_USER" => "HKCU", "HKEY_CLASSES_ROOT" => "HKCR", "HKEY_USERS" => "HKU", _ => "HKLM" };
                if (mode == "Exists") target.RegistryKeyExists = $"{hive}\\{key}"; else target.RegistryKeyMissing = $"{hive}\\{key}";
                if (!string.IsNullOrEmpty(V(condition, "ValueName")))
                    c.Warn($"\"{title}\": Registry-Wert \"{V(condition, "ValueName")}\" wird nicht verglichen, nur der Schlüssel geprüft.");
                if (B(condition, "MatchToWow6432"))
                    c.Warn($"\"{title}\": Registry-Bedingung prüft die 64-Bit-Ansicht statt WOW6432Node.");
                break;
            case "File":
                var fileMode = V(condition, "FileConditionMode");
                if (fileMode is "None" or null)
                    break;
                var file = System.IO.Path.Combine(c.Expand(V(condition, "Directory")), V(condition, "Filename") ?? "");
                if (fileMode == "Exists") target.FileExists = file; else target.FileMissing = file;
                if (V(condition, "FileVersionCompare") is not ("NoMatch" or null) || V(condition, "ProductVersionCompare") is not ("NoMatch" or null) || B(condition, "IncludeSubDirectories"))
                    c.Warn($"\"{title}\": Dateibedingung prüft nur, ob {file} existiert.");
                break;
            case "PowerShellVersion":
                if (V(condition, "Version") is not ("All" or null))
                    c.Warn($"\"{title}\": Bedingung PowerShell-Version entfällt.");
                break;
            case var other:
                c.Warn($"\"{title}\": Bedingung {other} wird nicht unterstützt und entfällt.");
                break;
        }
    }

    private static List<int> Codes(string? codes) =>
        (codes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(code => int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? (int?)value : null)
            .OfType<int>().ToList();

    private static string Quote(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>Wert eines Kindelements: Text oder Attribut value; leer und "null" gelten als nicht gesetzt.</summary>
    internal static string? V(XElement e, string name)
    {
        var child = e.Element(name);
        var value = child?.Attribute("value")?.Value ?? child?.Value;
        return string.IsNullOrEmpty(value) || value == "null" ? null : value;
    }

    private static bool B(XElement e, string name) => V(e, name) is "true" or "1";
}
