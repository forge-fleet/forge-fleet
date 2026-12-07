using System.Globalization;
using System.Text;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Renders <see cref="MetricFamily"/> values in the Prometheus text exposition format (version 0.0.4), the
/// shape a scraper parses. Kept separate from the store so a test can assert the text without a database
/// and the store stays a set of queries. SPEC §19.2.
/// </summary>
public static class PrometheusTextWriter
{
    /// <summary>
    /// The whole exposition: for each family a <c># HELP</c> line, a <c># TYPE</c> line, then one sample per
    /// series. A label value is escaped rather than assumed safe, because a run id or an error string could
    /// otherwise break the line a parser reads.
    /// </summary>
    public static string Write(IReadOnlyList<MetricFamily> families)
    {
        ArgumentNullException.ThrowIfNull(families);

        var builder = new StringBuilder();
        foreach (var family in families)
        {
            builder.Append("# HELP ").Append(family.Name).Append(' ').AppendLine(family.Help);
            builder.Append("# TYPE ").Append(family.Name).Append(' ').AppendLine(TypeName(family.Type));

            foreach (var sample in family.Samples)
            {
                // A histogram series carries a suffix (_bucket/_sum/_count); the TYPE line names the base.
                builder.Append(family.Name).Append(sample.Suffix);
                AppendLabels(builder, sample.Labels);
                builder.Append(' ').AppendLine(sample.Value.ToString("G", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static string TypeName(MetricType type) => type switch
    {
        MetricType.Gauge => "gauge",
        MetricType.Counter => "counter",
        MetricType.Histogram => "histogram",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unhandled metric type."),
    };

    private static void AppendLabels(StringBuilder builder, IReadOnlyList<KeyValuePair<string, string>> labels)
    {
        if (labels.Count == 0)
        {
            return;
        }

        builder.Append('{');
        for (var i = 0; i < labels.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder
                .Append(labels[i].Key)
                .Append("=\"")
                .Append(Escape(labels[i].Value))
                .Append('"');
        }

        builder.Append('}');
    }

    /// <summary>
    /// Escapes the three characters the text format reserves inside a label value: backslash, double quote,
    /// and newline. SPEC §16.3 — a value is stored as written, not mangled by the format it is printed in.
    /// </summary>
    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
