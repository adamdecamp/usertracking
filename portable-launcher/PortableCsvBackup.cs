using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// The CSV backup of a Commit request, made by the page (csvRows in app/csv-utils.ts) before Commit gave a file another
// name or left a missing one out of the records. Commit changes the same rows here. The columns are found by their
// names in the first row, so a column added on the page moves nothing; tests/csv-backup-columns.test.ts compares the
// names with the page's. A CSV whose first row does not have each of them once is not one this release knows: it is
// kept as it was sent, because a filename written to a guessed column would damage the backup.
internal sealed partial class PortableStorage
{
    private const string CsvEmailColumn = "Email";
    private const string CsvOrganizationColumn = "Storage organization";
    private const string CsvStatusColumn = "Status";
    private const string CsvFilenameColumn = "Filename";

    // Two users can have a record of the same name, and only one of them was changed, so the e-mail address tells whose
    // row it is. A row without one is changed by its filename.
    private static string PublicationCsvFilenames(
        string csv,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        HashSet<string> isolatedEvidenceFilenames = null
    )
    {
        if (renamed.Count == 0 && (isolatedEvidenceFilenames == null || isolatedEvidenceFilenames.Count == 0))
            return csv;
        var output = new StringBuilder(csv.Length);
        var cells = new List<string>();
        int[] columns = null;
        int start = 0;
        bool quoted = false;
        for (int index = 0; index <= csv.Length; index++)
        {
            if (index < csv.Length && csv[index] == '"')
            {
                if (quoted && index + 1 < csv.Length && csv[index + 1] == '"')
                {
                    index++;
                    continue;
                }
                quoted = !quoted;
            }
            if (index < csv.Length && (quoted || csv[index] != ',' && csv[index] != '\r' && csv[index] != '\n'))
                continue;
            cells.Add(csv.Substring(start, index - start));
            if (index < csv.Length && csv[index] == ',')
            {
                start = index + 1;
                continue;
            }
            if (columns == null)
            {
                columns = PublicationCsvColumns(cells);
                if (columns == null)
                    return csv;
            }
            else if (cells.Count > columns.Max())
                SetPublicationCsvRow(cells, columns, database, renamed, isolatedEvidenceFilenames);
            output.Append(String.Join(",", cells));
            cells.Clear();
            if (index < csv.Length)
            {
                if (csv[index] == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                {
                    output.Append("\r\n");
                    index++;
                }
                else
                    output.Append(csv[index]);
            }
            start = index + 1;
        }
        return output.ToString();
    }

    // Where the first row has the e-mail address, organization, status and filename. Null unless it has each once.
    private static int[] PublicationCsvColumns(List<string> header)
    {
        List<string> names = header.Select(CsvCellValue).ToList();
        string[] wanted = { CsvEmailColumn, CsvOrganizationColumn, CsvStatusColumn, CsvFilenameColumn };
        return wanted.All(name => names.Count(item => item == name) == 1)
            ? wanted.Select(name => names.IndexOf(name)).ToArray()
            : null;
    }

    // columns: PublicationCsvColumns.
    private static void SetPublicationCsvRow(
        List<string> cells,
        int[] columns,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        HashSet<string> isolatedEvidenceFilenames
    )
    {
        string email = CsvCellValue(cells[columns[0]]).Trim(),
            organization = CsvCellValue(cells[columns[1]]),
            status = CsvCellValue(cells[columns[2]]),
            filename = CsvCellValue(cells[columns[3]]),
            replacement;
        if (
            isolatedEvidenceFilenames != null
            && isolatedEvidenceFilenames.Contains(
                organization + "\0" + (email.Length == 0 ? "" : email + "\0") + filename
            )
        )
        {
            // The page's words for the SAAR of an In Progress user (saarDisplayStatus), which never reads Missing.
            cells[columns[2]] = CsvCell(
                status == "In Progress" || status == "Present (awaiting Close Out)" ? "In Progress" : "Missing"
            );
            cells[columns[3]] = CsvCell("");
        }
        else if (
            renamed.TryGetValue(filename, out replacement) && !KeepsFilename(database, email, filename, replacement)
        )
            cells[columns[3]] = CsvCell(replacement);
    }

    // The page puts ' before a value that Excel would take for a formula (safeCsv). The records have it without.
    private static bool IsCsvFormula(string value)
    {
        return value.Length > 0 && "=+-@\t".IndexOf(value[0]) >= 0;
    }

    private static string CsvCellValue(string cell)
    {
        string value =
            cell.Length >= 2 && cell[0] == '"' && cell[cell.Length - 1] == '"'
                ? cell.Substring(1, cell.Length - 2).Replace("\"\"", "\"")
                : cell;
        return value.StartsWith("'", StringComparison.Ordinal) && IsCsvFormula(value.Substring(1))
            ? value.Substring(1)
            : value;
    }

    private static string CsvCell(string value)
    {
        return "\"" + (IsCsvFormula(value) ? "'" : "") + value.Replace("\"", "\"\"") + "\"";
    }
}
