using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Shell;

/// <summary>Renders a <see cref="MeshTopologySnapshot"/> as a text table.</summary>
internal static class TopologyFormatter
{
    public static string Format(MeshTopologySnapshot topology)
    {
        // The location column only when some node has one (datacenter/rack).
        var located = topology.Nodes.Any(n => n.Location is { IsNone: false });
        string[] header = located ? ["Rank", "Address", "State", "Role", "Location"] : ["Rank", "Address", "State", "Role"];
        var rows = topology.Nodes.Select(n =>
        {
            string[] cells =
            [
                (n.Address == topology.Source ? "* " : "  ") + n.Rank,
                n.Address.ToString(),
                n.State.ToString().ToLowerInvariant() + (n.OutboundOnly ? " (outbound-only)" : ""),
                n.Role?.ToDisplayName() ?? "-",
            ];
            return located ? [.. cells, n.Location?.ToString() ?? "?"] : cells;
        }).ToList();

        var widths = Enumerable.Range(0, header.Length)
            .Select(column => rows.Select(r => r[column].Length).Append(header[column].Length).Max())
            .ToArray();

        var text = new StringBuilder();
        text.AppendLine($"Topology seen by {topology.Source} (metadata v{topology.MetadataVersion})");
        text.AppendLine($"Controller: {topology.Controller?.ToString() ?? "none"}");
        text.AppendLine();
        AppendRow(text, header, widths);
        foreach (var row in rows)
        {
            AppendRow(text, row, widths);
        }

        text.AppendLine("* answering node");
        return text.ToString();
    }

    private static void AppendRow(StringBuilder text, string[] cells, int[] widths)
    {
        // Rank right-aligned, other columns left-aligned.
        text.Append(cells[0].PadLeft(widths[0]));
        for (var column = 1; column < cells.Length; column++)
        {
            text.Append("  ").Append(column == cells.Length - 1 ? cells[column] : cells[column].PadRight(widths[column]));
        }

        text.AppendLine();
    }
}
