using System.Globalization;
using System.Text;
using Discovery.Core.Entities;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Exportação auditável de fechamentos Mini-PSA em CSV (UTF-8 BOM para Excel PT-BR,
/// com proteção contra formula injection) e PDF multi-página com WinAnsiEncoding
/// (preserva acentos PT-BR: á, é, í, ó, ú, ç, ã, õ, etc.).
/// </summary>
public sealed class BillingExportService
{
    public byte[] ExportCsv(WorklogClosing closing, IReadOnlyList<WorklogClosingItem> items, string clientName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Cliente;Competencia;Status;SHA256;Franquia Consumida (min);Banco Consumido (min);Pacotes Consumidos (min);Excedente (min);Valor Contrato;Valor Excedente;Total ({closing.Currency})");
        sb.AppendLine(string.Join(';',
            Csv(clientName),
            $"{closing.PeriodYear:D4}-{closing.PeriodMonth:D2}",
            Csv(closing.Status),
            Csv(closing.SnapshotSha256 ?? string.Empty),
            closing.IncludedConsumedMinutes,
            closing.BankConsumedMinutes,
            closing.PackConsumedMinutes,
            closing.OverageMinutes,
            closing.RetainerAmount.ToString("F2", CultureInfo.InvariantCulture),
            closing.OverageAmount.ToString("F2", CultureInfo.InvariantCulture),
            closing.TotalInvoiceAmount.ToString("F2", CultureInfo.InvariantCulture)));
        sb.AppendLine();
        sb.AppendLine("Data;Chamado;Titulo;Tecnico;Minutos;Tipo Hora;Multiplicador;Minutos Ponderados;Faturavel;Descricao");

        foreach (var item in items.OrderBy(i => i.WorkDate))
        {
            sb.AppendLine(string.Join(';',
                item.WorkDate.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                Csv(item.TicketNumber ?? item.TicketId.ToString()[..8]),
                Csv(item.TicketTitle),
                Csv(item.TechnicianName),
                item.Minutes,
                Csv(item.RateType),
                item.Multiplier.ToString("F2", CultureInfo.InvariantCulture),
                item.WeightedMinutes,
                item.IsBillable ? "Sim" : "Nao",
                Csv(item.Description ?? string.Empty)));
        }

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
        return result;
    }

    public byte[] ExportPdf(WorklogClosing closing, IReadOnlyList<WorklogClosingItem> items, string clientName)
    {
        var allLines = new List<string>
        {
            $"FECHAMENTO DE HORAS - {clientName}",
            $"Competência: {closing.PeriodYear:D4}-{closing.PeriodMonth:D2} | Status: {closing.Status}",
            $"Trabalhado: {closing.TotalWorkedMinutes} min | Faturável: {closing.BillableMinutes} min | Ponderado: {closing.WeightedBillableMinutes} min",
            $"Banco: {closing.BankConsumedMinutes} min | Franquia: {closing.IncludedConsumedMinutes} min | Pacotes: {closing.PackConsumedMinutes} min | Excedente: {closing.OverageMinutes} min",
            $"Valor Retainer: {closing.Currency} {closing.RetainerAmount:F2} | Excedente: {closing.Currency} {closing.OverageAmount:F2} | Total: {closing.Currency} {closing.TotalInvoiceAmount:F2}",
            $"SHA-256: {closing.SnapshotSha256 ?? "rascunho"}",
            "--------------------------------------------------------------------"
        };

        foreach (var item in items.OrderBy(i => i.WorkDate))
        {
            allLines.Add($"{item.WorkDate:yyyy-MM-dd} | #{item.TicketNumber ?? item.TicketId.ToString()[..8]} | {item.Minutes}m ({item.RateType}) | {(item.IsBillable ? "FAT" : "N/F")} | {Truncate(item.Description ?? item.TicketTitle, 42)}");
        }

        const int linesPerPage = 48;
        var pages = new List<List<string>>();
        for (var i = 0; i < allLines.Count; i += linesPerPage)
            pages.Add(allLines.GetRange(i, Math.Min(linesPerPage, allLines.Count - i)));
        if (pages.Count == 0)
            pages.Add(["Sem lançamentos."]);

        return BuildMultiPagePdf(pages);
    }

    private static byte[] BuildMultiPagePdf(IReadOnlyList<List<string>> pages)
    {
        var enc = Encoding.Latin1;
        var objects = new List<byte[]>();

        // 1: Catalog, 2: Pages (placeholder), 3: Font (WinAnsiEncoding)
        var pageObjectIds = new List<int>();
        for (var p = 0; p < pages.Count; p++)
            pageObjectIds.Add(4 + p * 2);

        objects.Add(enc.GetBytes("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n"));
        var kids = string.Join(' ', pageObjectIds.Select(id => $"{id} 0 R"));
        objects.Add(enc.GetBytes($"2 0 obj\n<< /Type /Pages /Kids [{kids}] /Count {pages.Count} >>\nendobj\n"));
        objects.Add(enc.GetBytes("3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\nendobj\n"));

        for (var p = 0; p < pages.Count; p++)
        {
            var pageObjId = 4 + p * 2;
            var contentObjId = pageObjId + 1;

            var content = new StringBuilder();
            content.Append("BT\n/F1 8.5 Tf\n40 800 Td\n13 TL\n");
            foreach (var line in pages[p])
                content.Append('(').Append(EscapePdfWinAnsi(line)).Append(") Tj T*\n");
            content.Append("ET\n");

            var streamBytes = enc.GetBytes(content.ToString());
            objects.Add(enc.GetBytes($"{pageObjId} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents {contentObjId} 0 R /Resources << /Font << /F1 3 0 R >> >> >>\nendobj\n"));

            using var ms = new MemoryStream();
            var hdr = enc.GetBytes($"{contentObjId} 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n");
            var ftr = enc.GetBytes("endstream\nendobj\n");
            ms.Write(hdr);
            ms.Write(streamBytes);
            ms.Write(ftr);
            objects.Add(ms.ToArray());
        }

        using var outMs = new MemoryStream();
        outMs.Write(enc.GetBytes("%PDF-1.4\n"));
        var offsets = new List<int> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add((int)outMs.Position);
            outMs.Write(obj);
        }

        var xrefStart = (int)outMs.Position;
        var xref = new StringBuilder();
        xref.Append($"xref\n0 {objects.Count + 1}\n");
        xref.Append("0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
            xref.Append($"{offsets[i]:D10} 00000 n \n");
        xref.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
        outMs.Write(enc.GetBytes(xref.ToString()));
        return outMs.ToArray();
    }

    private static string EscapePdfWinAnsi(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '(' or ')' or '\\')
                sb.Append('\\').Append(c);
            else if (c is >= ' ' and <= (char)255)
                sb.Append(c);
            else
                sb.Append('?');
        }
        return sb.ToString();
    }

    private static string Csv(string value)
    {
        var safe = value;
        if (safe.Length > 0 && safe[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            safe = "'" + safe;
        var escaped = safe.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..(max - 1)] + ".";
}
