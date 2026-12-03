# Plan: Pakete aus PDQ Deploy importieren

Ziel: vorhandene PDQ-Deploy-Pakete (XML-Export, "Export Package…") als `Package` mit `PackageStep`s übernehmen, ohne sie von Hand nachzubauen.

## Umfang

- Eingabe: eine oder mehrere `.xml`-Dateien aus PDQ Deploy (`<AdminArsenal.Export Code="PDQDeploy">` mit `<Package>`-Elementen).
- Ergebnis: neue Pakete, **nicht freigegeben** (`ApprovedUtc = null`), damit ein Admin sie vor dem Verteilen prüft.
- Installer-Dateien werden nicht mit exportiert. Sie kommen entweder per UNC (`SourcePath`) oder werden danach hochgeladen.

Nicht im Umfang: PDQ-Datenbank (`Database.db`), PDQ Connect, Zeitpläne, Ziele/Collections, Inventory-Daten.

## Zuordnung der Schritte

| PDQ-Schritt | Inventory `StepType` | Anmerkung |
|---|---|---|
| Install (`.msi`/`.exe`/`.msu`) | `Install` | `FileName` → `File` bzw. `SourcePath` (UNC), `Parameters` → `Arguments`, `SuccessCodes` → `SuccessCodes` |
| Command | `Command` | `Command` → `Script` |
| PowerShell | `PowerShell` | Skripttext → `Script` |
| Reboot | `Reboot` | Meldung → `Script` |
| Sleep | `Sleep` | → `Seconds` |
| File Copy | `FileCopy` | Quelle → `SourcePath`, Ziel → `Destination` |
| Nested Package | `NestedPackageId` | Auflösen über Paketname; fehlt es, im selben Import zuerst anlegen, sonst Warnung |
| Scan After Deployment | – | → Deployment-Option `ScanAfter`, kein Schritt |
| Message, Logoff, Delete Files u. a. | `PowerShell`-Ersatz oder überspringen | Mit Warnung im Importbericht |

Gemeinsame Felder: `RunAs` (Deploy User → `System`/`CredentialsUser`, Logged-on User → `LoggedOnUser`), Timeout → `TimeoutSeconds`, "Error Mode: Continue" → `ContinueOnError`, deaktivierte Schritte werden ausgelassen.

## Bedingungen

PDQ-Bedingungen je Schritt/Paket → `StepConditions`:

- O/S-Version → `MinOsVersion` / `BelowOsVersion`
- Architektur → `Architecture`
- Datei existiert/fehlt → `FileExists` / `FileMissing`
- Registry existiert/fehlt → `RegistryKeyExists` / `RegistryKeyMissing`
- Logged-on State → `UserLoggedOn`
- PowerShell-Bedingung, Registry-Wertvergleiche → nicht abbildbar, Warnung

Paketweite Bedingungen landen auf jedem Schritt (es gibt keine Paket-Bedingung, `Detection` ist etwas anderes).

## Variablen

`$(Repository)` → Pfad relativ zum Paketordner bzw. UNC des PDQ-Repositorys (im Importdialog angeben). Andere `$(…)`-Variablen bleiben stehen → Warnung.

## Umsetzung

1. `PdqImporter` in `Inventory.Core` (reines XML → `Package` + Warnungsliste, `System.Xml.Linq`, keine neue Abhängigkeit).
2. Upload-Seite unter Pakete ("Aus PDQ importieren"): Datei wählen, Repository-Pfad angeben, Vorschau mit Warnungen, Import.
3. Tests mit echten, anonymisierten Exporten in `tests/` (je ein Paket pro Schritttyp).

## Offene Fragen

- Echte Beispiel-Exporte nötig: genaue Element-/Attributnamen je PDQ-Version vor der Umsetzung prüfen.
- Sollen Installer vom PDQ-Repository ins Paket-Repository kopiert werden, oder genügt der UNC-Verweis?
- Doppelte Namen: überspringen, umbenennen oder überschreiben?
