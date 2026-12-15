using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Localization;

namespace Inventory.Data.Services;

/// <summary>
/// Liest die Pakete aus einer Kopie der PDQ-Deploy-Datenbank (Database.db) und baut daraus denselben Aufbau wie der
/// XML-Export, damit <see cref="Inventory.Core.Pdq.PdqImporter"/> beide Quellen gleich behandelt. Öffnet nur lesend
/// und liest nur Paket-, Schritt-, Bedingungs- und Variablentabellen, nie Zugangsdaten.
/// </summary>
public static class PdqDatabaseReader
{
    /// <summary>Mit dieser Version geprüft; bei anderen steht ein Hinweis im Ergebnis.</summary>
    public const string TestedVersion = "20.2";

    public sealed record Result(List<XElement> Packages, string? Repository, string? Warning);

    /// <summary>Höchstzahl Zeilen je Abfrage; eine echte Datenbank hat weit weniger, eine präparierte Datei endet hier.</summary>
    internal const int MaxRows = 2_000_000;

    /// <summary>
    /// Nur gewöhnliche Tabellen lesen: Eine hochgeladene Datei könnte unter diesem Namen eine (rekursive) Sicht oder eine
    /// virtuelle Tabelle anlegen, die SQLite auch bei schreibgeschütztem Zugriff ausführt.
    /// </summary>
    internal static void RequireTables(SqliteConnection db, string invalid, params string[] names)
    {
        foreach (var name in names)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name";
            command.Parameters.AddWithValue("$name", name);
            if (command.ExecuteScalar() is not string sql || sql.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(invalid);
            // Berechnete Spalten (hidden 2 und 3) wertet SQLite beim Lesen aus, auch schreibgeschützt: beliebig große Werte.
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_xinfo($name) WHERE hidden <> 0";
            if (Convert.ToInt64(command.ExecuteScalar()) != 0)
                throw new InvalidDataException(invalid);
        }
    }

    public static Result Read(string path, IStringLocalizer L)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();

        string invalid = L["Not a PDQ Deploy database."];
        string? version;
        try
        {
            RequireTables(db, invalid, "DatabaseInfo", "SystemVariables", "PackageDefinitions", "PackageSteps", "PackageStepConditions", "Packages");
            version = Scalar(db, "SELECT Version FROM DatabaseInfo LIMIT 1");
        }
        catch (SqliteException)
        {
            throw new InvalidDataException(L["Not a PDQ Deploy database."]);
        }
        var warning = version?.StartsWith(TestedVersion + ".", StringComparison.Ordinal) == true
            ? null
            : L["PDQ Deploy database version {0}; tested is {1}. Please check the preview closely.", version ?? "?", TestedVersion].Value;
        var repository = Scalar(db, "SELECT Value FROM SystemVariables WHERE Name = 'Repository'");

        var definitions = ById(Rows(db, "SELECT * FROM PackageDefinitions"), "PackageDefinitionId", invalid);
        var steps = Rows(db, "SELECT * FROM PackageSteps ORDER BY PackageDefinitionId, Sequence").ToList();
        var details = new Dictionary<string, Dictionary<long, XElement>>();
        foreach (var type in steps.Select(s => Text(s, "StepType")).Distinct())
        {
            RequireTables(db, invalid, Sanitize(type) + "Steps");
            details[type] = ById(Rows(db, $"SELECT * FROM \"{Sanitize(type)}Steps\""), "PackageStepId", invalid);
        }

        var conditions = Rows(db, "SELECT * FROM PackageStepConditions ORDER BY Sequence").ToList();
        var conditionDetails = new Dictionary<string, Dictionary<long, XElement>>();
        foreach (var type in conditions.Select(c => Text(c, "TypeName")).Distinct())
        {
            RequireTables(db, invalid, "PackageStepCondition" + Sanitize(type));
            conditionDetails[type] = ById(Rows(db, $"SELECT * FROM \"PackageStepCondition{Sanitize(type)}\""), "PackageStepConditionId", invalid);
        }
        XElement ConditionList(IEnumerable<XElement> rows) => new("Conditions", rows.Select(c =>
        {
            var type = Text(c, "TypeName");
            var element = new XElement("PackageStepCondition", new XElement("TypeName", type));
            if (conditionDetails[type].TryGetValue(Id(c, "PackageStepConditionId"), out var detail))
                element.Add(detail.Elements());
            return element;
        }));
        var stepConditions = conditions.Where(c => Text(c, "PackageStepId") != "").ToLookup(c => Id(c, "PackageStepId"));
        var packageConditions = conditions.Where(c => Text(c, "PackageStepId") == "").ToLookup(c => Id(c, "PackageDefinitionId"));
        var stepsByDefinition = steps.ToLookup(s => Id(s, "PackageDefinitionId"));
        // Schritt-IDs sind in PDQ eindeutig; doppelte vervielfachten die Bedingungen je Schritt.
        var stepIds = new HashSet<long>();
        if (!steps.All(s => stepIds.Add(Id(s, "PackageStepId"))))
            throw new InvalidDataException(invalid);
        // Viele Pakete auf derselben Definition vervielfachen deren Schritte; die Ausgabe insgesamt ist begrenzt wie jede Tabelle.
        long emitted = 0;

        // Das Auto Download Archive enthält nur ältere Bibliotheksversionen.
        var packages = new List<XElement>();
        foreach (var package in Rows(db, @"SELECT * FROM Packages WHERE Path LIKE 'Packages\%' OR Path LIKE 'Private Packages\%' ORDER BY Path"))
        {
            var definitionId = Id(package, "PackageDefinitionId");
            emitted += 1 + packageConditions[definitionId].Count() + stepsByDefinition[definitionId].Sum(s => 1 + stepConditions[Id(s, "PackageStepId")].Count());
            if (emitted > MaxRows)
                throw new InvalidDataException(invalid);
            var definition = definitions.TryGetValue(definitionId, out var d) ? new XElement("PackageDefinition", d.Elements()) : new XElement("PackageDefinition");
            definition.Add(ConditionList(packageConditions[definitionId]));
            definition.Add(new XElement("Steps", stepsByDefinition[definitionId].Select(s =>
            {
                var type = Text(s, "StepType");
                var id = Id(s, "PackageStepId");
                // Zuerst die gemeinsamen Spalten: bei doppelten Namen (RunAs) gilt die aus PackageSteps.
                var element = new XElement(type + "Step", s.Elements(), new XElement("TypeName", type), ConditionList(stepConditions[id]));
                if (details[type].TryGetValue(id, out var detail))
                    element.Add(detail.Elements());
                return element;
            })));
            package.Add(definition);
            packages.Add(package);
        }
        return new Result(packages, repository, warning);
    }

    /// <summary>Löscht eine temporäre Kopie samt der Nebendateien, die SQLite beim Lesen einer WAL-Datenbank anlegt.</summary>
    public static void DeleteCopy(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            File.Delete(file);
    }

    private static string Sanitize(string name) =>
        name.All(char.IsLetterOrDigit) ? name : throw new InvalidDataException($"Unexpected type name \"{name}\".");

    private static string? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() is { } value and not DBNull ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Jede Zeile als Element mit einem Kindelement je Spalte; NULL wird wie im Export zu value="null".</summary>
    private static IEnumerable<XElement> Rows(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        for (var count = 0; reader.Read(); count++)
        {
            if (count == MaxRows)
                throw new InvalidDataException($"More than {MaxRows} rows in one table.");
            var row = new XElement("Row");
            for (var i = 0; i < reader.FieldCount; i++)
                row.Add(reader.IsDBNull(i)
                    ? new XElement(reader.GetName(i), new XAttribute("value", "null"))
                    : new XElement(reader.GetName(i), Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)));
            yield return row;
        }
    }

    private static string Text(XElement row, string name) => row.Element(name) is { } e && e.Attribute("value") is null ? e.Value : "";

    /// <summary>Doppelte IDs gibt es nur in einer kaputten oder präparierten Datei.</summary>
    private static Dictionary<long, XElement> ById(IEnumerable<XElement> rows, string key, string invalid)
    {
        var map = new Dictionary<long, XElement>();
        foreach (var row in rows)
            if (!map.TryAdd(Id(row, key), row))
                throw new InvalidDataException(invalid);
        return map;
    }

    private static long Id(XElement row, string name) => long.TryParse(Text(row, name), out var id) ? id : 0;
}
