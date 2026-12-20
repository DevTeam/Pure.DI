namespace Pure.DI.Core.AiAssist;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Renders the facts of a project as the line-delimited JSON the AI tool reads. The generator writes
/// this file itself, so the format lives here as a small piece of code rather than as a dependency of
/// the analyzer: a container generator that referenced the format package would have to ship that
/// package into the compiler process, and the format is one record per line, which is a writer and a
/// reader of a few hundred lines.
///
/// The output has to be the same bytes as the writer of the format produces, otherwise a reader that
/// validates a file, or a diff between two builds, would report changes that are not there:
/// <list type="bullet">
/// <item>UTF-8 without a byte order mark, <c>\n</c> line breaks, one record per line;</item>
/// <item>the lower camel case names of the fields, in the declared order of a record;</item>
/// <item>a string escaped the way <c>System.Text.Json</c> escapes it with the relaxed encoder;</item>
/// <item>the meta line first, the rest ordered by the whole line with the ordinal comparison;</item>
/// <item>a fingerprint that hashes the record lines, the meta line excluded.</item>
/// </list>
/// </summary>
static class AiFactsWriter
{
    private const string GeneratorName = "Pure.DI";
    private const int SchemaVersion = 1;

    /// <summary>The text of the facts file, with the fingerprint already in the meta line.</summary>
    public static string Render(AiFactsPayload payload)
    {
        var records = Records(payload);
        records.Sort(StringComparer.Ordinal);

        var text = new StringBuilder();
        text.Append(Meta(payload, records)).Append('\n');
        foreach (var record in records)
        {
            text.Append(record).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// Replaces the facts file whole. The text goes to a temporary file next to the target and the
    /// temporary file is then moved over the target, so a reader never sees half a file and a failed
    /// write leaves the previous facts in place.
    /// </summary>
    public static void Write(string path, string text)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            Replace(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                    // A leftover temporary file is not worth failing a build over.
                }
            }
        }
    }

    private static void Replace(string temporary, string path)
    {
        // A build may run two generators at once and a reader may hold the file open, so the
        // replacement is retried a few times before the failure is passed to the caller.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(temporary, path, null);
                    }
                    catch (Exception exception) when (exception is IOException or PlatformNotSupportedException)
                    {
                        // File.Replace is not available everywhere, and a plain overwrite is enough:
                        // the facts are a report, so a reader that loses the race reads the new file.
                        File.Delete(path);
                        File.Move(temporary, path);
                    }
                }
                else
                {
                    File.Move(temporary, path);
                }

                return;
            }
            catch (Exception exception) when (attempt < 5 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10);
            }
        }
    }

    private static string Meta(AiFactsPayload payload, List<string> records)
    {
        var text = new StringBuilder();
        text.Append("{\"kind\":\"meta\"");
        text.Append(",\"schema\":").Append(Number(SchemaVersion));
        text.Append(",\"generator\":").Append(String(GeneratorName));
        text.Append(",\"generatorVersion\":").Append(String(payload.GeneratorVersion));
        text.Append(",\"assembly\":").Append(String(payload.Assembly));
        text.Append(",\"fingerprint\":").Append(String(Fingerprint(records)));
        text.Append(",\"setups\":").Append(Number(payload.Compositions.Count));
        text.Append('}');
        return text.ToString();
    }

    /// <summary>
    /// The SHA256 of the record lines joined by a line feed, in lowercase hexadecimal. The meta line
    /// carries the fingerprint, so the hash covers the records alone; a reader compares the value with
    /// the fingerprint of the copy a snapshot holds to tell whether the facts are current.
    /// </summary>
    private static string Fingerprint(List<string> records)
    {
        var text = new StringBuilder();
        for (var index = 0; index < records.Count; index++)
        {
            if (index > 0)
            {
                text.Append('\n');
            }

            text.Append(records[index]);
        }

        using var algorithm = SHA256.Create();
        var hash = algorithm.ComputeHash(new UTF8Encoding(false).GetBytes(text.ToString()));
        var result = new StringBuilder(hash.Length * 2);
        foreach (var value in hash)
        {
            result.Append(value.ToString("x2", CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }

    private static List<string> Records(AiFactsPayload payload)
    {
        var records = new List<string>();
        foreach (var composition in payload.Compositions)
        {
            records.Add(Setup(composition));

            foreach (var root in composition.Roots)
            {
                records.Add(Root(composition, root));
            }

            foreach (var binding in composition.Bindings)
            {
                records.Add(Binding(composition, binding));
            }

            foreach (var edge in composition.Edges)
            {
                records.Add(Edge(composition, edge));
            }
        }

        // A diagnostic is reported once for the run rather than once per composition: it describes the
        // project, and repeating it under every composition would multiply one problem into several.
        // It is attributed to the first composition, which is the one the reader shows it under.
        if (payload.Diagnostics.Count == 0 || payload.Compositions.Count == 0)
        {
            return records;
        }

        var firstComposition = payload.Compositions[0];
        foreach (var diagnostic in payload.Diagnostics)
        {
            records.Add(Diagnostic(firstComposition, diagnostic));
        }

        return records;
    }

    private static string Setup(AiComposition composition) =>
        "{\"kind\":\"setup\",\"composition\":" + String(composition.Name) + "}";

    private static string Root(AiComposition composition, AiRoot root)
    {
        var text = new StringBuilder();
        text.Append("{\"kind\":\"root\"");
        text.Append(",\"composition\":").Append(String(composition.Name));
        text.Append(",\"name\":").Append(String(root.Name));
        text.Append(",\"type\":").Append(String(root.Type));
        text.Append(",\"isPublic\":").Append(root.IsPublic ? "true" : "false");
        text.Append(",\"args\":").Append(Number(root.Args));
        text.Append('}');
        return text.ToString();
    }

    private static string Binding(AiComposition composition, AiBinding binding)
    {
        var text = new StringBuilder();
        text.Append("{\"kind\":\"binding\"");
        text.Append(",\"composition\":").Append(String(composition.Name));
        text.Append(",\"id\":").Append(Number(binding.Id));
        text.Append(",\"contracts\":[");
        var first = true;
        foreach (var contract in binding.Contracts)
        {
            if (!first)
            {
                text.Append(',');
            }

            text.Append(String(contract));
            first = false;
        }

        text.Append(']');
        text.Append(",\"tag\":").Append(String(binding.Tag));
        text.Append(",\"lifetime\":").Append(String(binding.Lifetime));
        text.Append(",\"implementation\":").Append(String(binding.Implementation));
        text.Append(",\"source\":").Append(String(binding.Source));
        text.Append('}');
        return text.ToString();
    }

    private static string Edge(AiComposition composition, AiEdge edge)
    {
        var text = new StringBuilder();
        text.Append("{\"kind\":\"edge\"");
        text.Append(",\"composition\":").Append(String(composition.Name));
        text.Append(",\"consumer\":").Append(String(edge.Consumer));
        text.Append(",\"injection\":").Append(String(edge.Injection));
        text.Append(",\"tag\":").Append(String(edge.Tag));
        text.Append(",\"dependency\":").Append(String(edge.Dependency));
        text.Append(",\"position\":").Append(edge.Position is {} position ? Number(position) : "null");
        text.Append('}');
        return text.ToString();
    }

    private static string Diagnostic(AiComposition composition, AiDiagnostic diagnostic)
    {
        var text = new StringBuilder();
        text.Append("{\"kind\":\"diagnostic\"");
        text.Append(",\"composition\":").Append(String(composition.Name));
        text.Append(",\"id\":").Append(String(diagnostic.Id));
        text.Append(",\"message\":").Append(String(diagnostic.Message));
        text.Append('}');
        return text.ToString();
    }

    private static string Number(int value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string String(string? value) =>
        value is null ? "null" : "\"" + Escape(value) + "\"";

    /// <summary>
    /// Escapes a string exactly as the relaxed encoder of <c>System.Text.Json</c> does, which keeps a
    /// readable identifier readable while a control character still cannot break the line. The set of
    /// characters that are escaped is the one of the format: the quote, the backslash, the two dozen
    /// characters that have a short form, the characters that a consumer could read as a line break,
    /// and the ones that have no meaning at all.
    /// </summary>
    private static string Escape(string value)
    {
        var text = new StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var symbol = value[index];
            switch (symbol)
            {
                case '"':
                    text.Append("\\\"");
                    continue;
                case '\\':
                    text.Append("\\\\");
                    continue;
                case '\b':
                    text.Append("\\b");
                    continue;
                case '\t':
                    text.Append("\\t");
                    continue;
                case '\n':
                    text.Append("\\n");
                    continue;
                case '\f':
                    text.Append("\\f");
                    continue;
                case '\r':
                    text.Append("\\r");
                    continue;
            }

            if (char.IsHighSurrogate(symbol))
            {
                // A valid pair is written as two escapes, so the reader gets the same character; an
                // unpaired half has no character at all and becomes the replacement character.
                if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    AppendEscaped(text, symbol);
                    AppendEscaped(text, value[index + 1]);
                    index++;
                }
                else
                {
                    text.Append("\\uFFFD");
                }

                continue;
            }

            if (char.IsLowSurrogate(symbol))
            {
                text.Append("\\uFFFD");
                continue;
            }

            var category = char.GetUnicodeCategory(symbol);
            var escape =
                category == UnicodeCategory.Control
                || category == UnicodeCategory.PrivateUse
                || category == UnicodeCategory.OtherNotAssigned
                || category == UnicodeCategory.LineSeparator
                || category == UnicodeCategory.ParagraphSeparator
                || category == UnicodeCategory.SpaceSeparator && symbol != ' ';

            // The byte order mark is the one character of the format category that is escaped too:
            // a reader that looks for a mark at the start of the file must not find one mid-line.
            if (escape || symbol == '\uFEFF')
            {
                AppendEscaped(text, symbol);
            }
            else
            {
                text.Append(symbol);
            }
        }

        return text.ToString();
    }

    private static void AppendEscaped(StringBuilder text, char symbol) =>
        text.Append("\\u").Append(((int)symbol).ToString("X4", CultureInfo.InvariantCulture));
}
