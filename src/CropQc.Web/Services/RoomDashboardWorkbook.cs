using System.Globalization;
using CropQc.Shared.Time;
using CropQc.Web.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace CropQc.Web.Services;

// Presents the read-only snapshot; all evidence aggregation is independent of worksheet filtering.
public static class RoomDashboardWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly IBusinessTimeService Time = new PacificBusinessTimeService(new SystemClock());
    private sealed record Value(object? Data, bool Numeric = false, bool Decimal = false);
    private static Value S(string? value) => new(value);
    private static Value N(int? value) => new(value, true);
    private static Value D(decimal? value) => new(value, true, true);

    public static string FileName(RoomDashboardExportSnapshot snapshot)
    {
        var name = snapshot.Scope == RoomExportScope.Room
            ? $"{snapshot.Rooms.Single().Facility}_{snapshot.Rooms.Single().RoomCode}"
            : snapshot.Scope == RoomExportScope.All ? "All_Rooms" : "Filtered_Rooms";
        var safe = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return $"CropQC_{safe[..Math.Min(safe.Length, 90)]}_{Time.ToPacific(snapshot.AsOfUtc):yyyy-MM-dd_HHmmss}.xlsx";
    }

    public static byte[] Build(RoomDashboardExportSnapshot snapshot)
    {
        var has60 = snapshot.Lots.Any(x => x.Pressure.Change60 is not null);
        var has90 = snapshot.Lots.Any(x => x.Pressure.Change90 is not null);
        var sizes = RoomQualityProfileMath.DisplaySizes(snapshot.Lots.SelectMany(x => x.Lot.QualityProfile.Sizes)
            .Where(x => x.MeasuredFruitCount > 0).Select(x => x.Size)).Order().ToList();
        var headers = new List<string> { "Facility", "Room", "Grower", "Lot", "Variety", "Organic /\nConventional", "Current Bins", "Receiving Pressure (lb)", "Current Pressure (lb)", "30-Day Change (lb)" };
        if (has60) headers.Add("60-Day Change (lb)");
        if (has90) headers.Add("90-Day Change (lb)");
        headers.AddRange(["Since Receiving (lb)", "Receiving Starch", "Total Fruit Sized"]);
        var sizedColumn = headers.Count;
        headers.AddRange(sizes.Select(x => x.ToString(CultureInfo.InvariantCulture)));
        headers.AddRange(["Total Fruit Inspected", "Defects"]);
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook, true))
        {
            var book = document.AddWorkbookPart();
            book.Workbook = new Workbook(new Sheets());
            book.AddNewPart<WorkbookStylesPart>().Stylesheet = Styles();
            var part = book.AddNewPart<WorksheetPart>();
            var sheet = new Worksheet(new SheetProperties(new PageSetupProperties { FitToPage = true }));
            sheet.Append(new SheetViews(new SheetView(new Pane { HorizontalSplit = 4, VerticalSplit = 8, TopLeftCell = "E9", ActivePane = PaneValues.BottomRight, State = PaneStateValues.Frozen }) { WorkbookViewId = 0, ShowGridLines = false, ZoomScale = 85 }));
            var columns = new Columns();
            for (var i = 1; i <= headers.Count; i++)
            {
                var width = i switch { 1 => 9, 2 => 12, 3 => 25, 4 => 13, 5 => 20, 6 => 17, 7 => 11, _ => 12 };
                if (i > sizedColumn && i <= sizedColumn + sizes.Count) width = 6;
                if (i == headers.Count) width = 48;
                columns.Append(new Column { Min = (uint)i, Max = (uint)i, Width = width, CustomWidth = true });
            }
            sheet.Append(columns);
            var data = new SheetData(); sheet.Append(data);
            var merges = new MergeCells();
            var lastColumn = ColumnName(headers.Count);
            void Note(string text, uint style = 12, double height = 22)
            {
                AddRow([S(text)], 0, height, style);
                var row = data.ChildElements.Count;
                merges.Append(new MergeCell { Reference = $"A{row}:{lastColumn}{row}" });
            }
            Note("Rooms QC summary", 11, 32);
            var scope = snapshot.Scope switch { RoomExportScope.All => "All rooms", RoomExportScope.Filtered => "Filtered rooms", _ => "Individual room" };
            Note($"{scope} | {string.Join(", ", snapshot.Rooms.Select(x => x.Facility).Distinct())} | As of {Time.ToPacific(snapshot.AsOfUtc):MM/dd/yyyy HH:mm} Pacific | {snapshot.Rooms.Count:N0} room(s)");
            Note(snapshot.Scope == RoomExportScope.Filtered
                ? $"Applied filters: facility {snapshot.Filter.Facility}; location {snapshot.Filter.EbsLocation}; variety {(string.IsNullOrEmpty(snapshot.Filter.Variety) ? "All" : snapshot.Filter.Variety)}; status {snapshot.Filter.RoomStatus}. Mixed rooms retain all their lots."
                : snapshot.Scope == RoomExportScope.All ? "All active rooms, including empty rooms." : "Selected room, independent of page filters.");
            Note("Blank measurements = unavailable. 0 = measured zero. Blank Defects = completed inspections with no defects. No QC = no applicable inspection.");
            Note("QC follows lot identity, not exact sample-to-bin ancestry. Shared observations repeat across rooms; do not add room evidence totals together.");
            Note("Room totals cover the full exported room; Excel filters do not recalculate them. Sorting is locked to keep room groups together.");
            var groupLabels = Enumerable.Repeat(S(""), headers.Count).ToArray();
            groupLabels[0] = S("INVENTORY"); groupLabels[7] = S("PRESSURE & STARCH");
            groupLabels[sizedColumn - 1] = S(sizes.Count < 3 ? "SIZING" : "SIZING — MEASURED FRUIT COUNTS"); groupLabels[^2] = S("DEFECT INSPECTIONS");
            AddRow(groupLabels, 0, 24, 10);
            foreach (var (start, end) in new[] { (1, 7), (8, sizedColumn - 1), (sizedColumn, sizedColumn + sizes.Count), (headers.Count - 1, headers.Count) })
                if (end > start) merges.Append(new MergeCell { Reference = $"{ColumnName(start)}7:{ColumnName(end)}7" });
            AddRow(headers.Select(S).ToArray(), 0, 64, 9);
            var stripe = 0;
            foreach (var room in snapshot.Rooms)
            {
                var lots = snapshot.Lots.Where(x => x.Lot.RoomId == room.RoomId).ToList();
                foreach (var item in lots)
                {
                    var lot = item.Lot;
                    var organic = lot.IsOrganic switch { true => "Organic", false => "Conventional", _ => "Unknown" };
                    var values = new List<Value> { S(room.Facility), S(room.RoomCode), S(lot.GrowerName), S(lot.LotCode), S(lot.CanonicalVarietyName), S(organic), N(lot.CurrentBins) };
                    AppendMetrics(values, item.Pressure, lot.QualityProfile, item.Inspections);
                    AddRow(values, stripe++ % 2, RowHeight(values));
                }
                var quality = RoomQualityProfileMath.Combine(lots.Select(x => (x.EvidenceIdentity, x.Lot.CurrentBins, (RoomQualityProfileViewModel?)x.Lot.QualityProfile)));
                var total = new List<Value> { S(room.Facility), S(room.RoomCode), S(lots.Count == 0 ? "EMPTY ROOM" : "ROOM TOTAL"), S(""), S(""), S(""), N(room.CurrentBinsCount ?? 0) };
                AppendMetrics(total, RoomExportMath.WeightedPressure(lots), quality, lots.SelectMany(x => x.Inspections));
                AddRow(total, 2, RowHeight(total));
            }
            var lastDataRow = data.ChildElements.Count;
            if (snapshot.Rooms.Count == 0) Note("No rooms match the applied filters.");
            Note("Room quality uses current-bin weighting separately for each available measurement. Counts are raw observations, never multiplied by bins.");
            Note("Pressure: latest Receiving/Door/Lot measurement; 30-day trend uses 21–45 days. 60/90-day trends require at least 60/90 days, within 90/135 days.");
            Note("Receiving pressure uses the latest receiving sample; starch pools valid receiving readings only. Incomplete inspections are labeled; unknown denominators are not estimated.");
            Note("Print: Tabloid 11 × 17, landscape, one page wide. For Letter: Page Layout > Size > Letter; retain Width 1 page and Height Automatic.");
            // Locked cells prevent Excel sorting static subtotal blocks into unrelated lots. AutoFilter,
            // selection, row/column sizing remain available. No password; users can unprotect a copy.
            sheet.Append(new SheetProtection { Sheet = true, Sort = true, AutoFilter = false, SelectLockedCells = false, FormatColumns = false, FormatRows = false });
            sheet.Append(new AutoFilter { Reference = $"A8:{lastColumn}{Math.Max(8, lastDataRow)}" });
            sheet.Append(merges);
            sheet.Append(new PageMargins { Left = .25, Right = .25, Top = .4, Bottom = .4, Header = .15, Footer = .15 });
            sheet.Append(new PageSetup { PaperSize = 3, Orientation = OrientationValues.Landscape, FitToWidth = 1, FitToHeight = 0 });
            sheet.Append(new HeaderFooter(new OddFooter { Text = "&LRooms QC summary&CPage &P of &N&R&D" }));
            part.Worksheet = sheet;
            book.Workbook.Sheets!.Append(new Sheet { Name = "Room QC Summary", SheetId = 1, Id = book.GetIdOfPart(part) });
            book.Workbook.Append(new DefinedNames(
                new DefinedName { Name = "_xlnm.Print_Titles", LocalSheetId = 0, Text = "'Room QC Summary'!$7:$8" },
                new DefinedName { Name = "_xlnm.Print_Area", LocalSheetId = 0, Text = $"'Room QC Summary'!$A$1:${lastColumn}${data.ChildElements.Count}" }));
            book.Workbook.Save();

            void AppendMetrics(List<Value> values, RoomExportPressure p, RoomQualityProfileViewModel q, IEnumerable<RoomExportInspection> inspections)
            {
                values.AddRange([D(p.Receiving), D(p.Current), D(p.Change30)]);
                if (has60) values.Add(D(p.Change60));
                if (has90) values.Add(D(p.Change90));
                values.AddRange([D(p.SinceReceiving), D(q.ReceivingStarch), N(q.ValidSizeFruitCount > 0 ? q.ValidSizeFruitCount : null)]);
                values.AddRange(sizes.Select(size => N(q.ValidSizeFruitCount > 0 ? q.Sizes.FirstOrDefault(x => x.Size == size)?.MeasuredFruitCount ?? 0 : null)));
                var inspection = RoomExportMath.InspectionSummary(inspections);
                values.Add(N(inspection.Inspected)); values.Add(S(inspection.Text));
            }
            void AddRow(IEnumerable<Value> values, int band, double height, uint? fixedStyle = null)
            {
                var rowIndex = (uint)data.ChildElements.Count + 1;
                var row = new Row { RowIndex = rowIndex, Height = height, CustomHeight = true };
                var col = 0;
                foreach (var value in values)
                {
                    var cell = new Cell { CellReference = $"{ColumnName(++col)}{rowIndex}", StyleIndex = fixedStyle ?? (uint)(band * 3 + (value.Decimal ? 2 : value.Numeric ? 1 : 0)) };
                    if (value.Data is not null)
                    {
                        if (value.Numeric) { cell.DataType = CellValues.Number; cell.CellValue = new(Convert.ToString(value.Data, CultureInfo.InvariantCulture)!); }
                        else { cell.DataType = CellValues.InlineString; cell.InlineString = new InlineString(new Text(Clean(value.Data.ToString()!)) { Space = SpaceProcessingModeValues.Preserve }); }
                    }
                    row.Append(cell);
                }
                data.Append(row);
            }
        }
        return stream.ToArray();
    }

    private static double RowHeight(IReadOnlyList<Value> values) => Math.Min(409, Math.Max(24, Math.Max(
        Math.Ceiling((values[2].Data?.ToString()?.Length ?? 0) / 23d),
        Math.Ceiling((values[^1].Data?.ToString()?.Length ?? 0) / 43d)) * 16 + 8));
    private static string Clean(string value) => new(value.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').Take(32767).ToArray());
    private static string ColumnName(int n)
    {
        var result = "";
        while (n > 0) { n--; result = (char)('A' + n % 26) + result; n /= 26; }
        return result;
    }
    private static Stylesheet Styles()
    {
        var formats = new NumberingFormats(new NumberingFormat { NumberFormatId = 164, FormatCode = "0.00;[Red]-0.00;0.00" });
        Font Font(bool bold, int size) => new(bold ? new Bold() : new Bold { Val = false }, new FontSize { Val = size }, new Color { Rgb = "FF263746" }, new FontName { Val = "Aptos" });
        var fonts = new Fonts(Font(false, 11), Font(true, 11), Font(false, 20), Font(false, 10));
        Fill Fill(string color) => new(new PatternFill(new ForegroundColor { Rgb = color }, new BackgroundColor { Indexed = 64 }) { PatternType = PatternValues.Solid });
        var fills = new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 }), Fill("FFF5F7F8"), Fill("FFDDE7EE"), Fill("FFEBEFF2"));
        var borders = new Borders(new Border(), new Border(new LeftBorder(), new RightBorder(), new TopBorder(new Color { Rgb = "FFA8BDCC" }) { Style = BorderStyleValues.Thin }, new BottomBorder(), new DiagonalBorder()));
        CellFormat Format(uint font, uint fill, uint number, uint border = 0, bool center = false) => new(new Alignment { Vertical = VerticalAlignmentValues.Center, WrapText = true, Horizontal = center ? HorizontalAlignmentValues.Center : number > 0 ? HorizontalAlignmentValues.Right : HorizontalAlignmentValues.Left })
        { FontId = font, FillId = fill, BorderId = border, NumberFormatId = number, ApplyAlignment = true, ApplyNumberFormat = true, ApplyFill = true, ApplyBorder = true };
        var cells = new CellFormats();
        for (uint band = 0; band < 3; band++)
            foreach (uint number in new uint[] { 0, 3, 164 }) cells.Append(Format(band == 2 ? 1u : 0u, band == 0 ? 0u : band + 1, number, band == 2 ? 1u : 0u));
        cells.Append(Format(1, 4, 0, center: true), Format(1, 4, 0), Format(2, 0, 0), Format(3, 0, 0));
        return new Stylesheet(formats, fonts, fills, borders, new CellStyleFormats(new CellFormat()), cells, new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }));
    }
}

public static class RoomExportMath
{
    public static RoomExportPressure WeightedPressure(IReadOnlyList<RoomExportLot> lots)
    {
        decimal? Mean(Func<RoomExportPressure, decimal?> select)
        {
            var applicable = lots.Where(x => x.Lot.CurrentBins > 0 && select(x.Pressure) is not null).ToList();
            return applicable.Count == 0 ? null : applicable.Sum(x => x.Lot.CurrentBins * select(x.Pressure)!.Value) / applicable.Sum(x => x.Lot.CurrentBins);
        }
        return new(Mean(x => x.Receiving), Mean(x => x.Current), Mean(x => x.Change30), Mean(x => x.Change60), Mean(x => x.Change90), Mean(x => x.SinceReceiving));
    }

    public static (int? Inspected, string Text) InspectionSummary(IEnumerable<RoomExportInspection> sources)
    {
        var samples = sources.DistinctBy(x => x.SampleId).ToList();
        var inspected = samples.Sum(x => x.Inspected);
        var missingDenominator = samples.Any(x => x.MissingDefectDenominator);
        var incomplete = samples.Any(x => x.Incomplete);
        var defects = samples.SelectMany(x => x.Defects).GroupBy(x => x.ClassificationId)
            .Select(g => new { g.First().Name, Count = g.Sum(x => x.Count) }).Where(x => x.Count > 0).OrderBy(x => x.Name).ToList();
        var text = string.Join(", ", defects.Select(x => missingDenominator ? $"{x.Name} {x.Count}" : $"{x.Name} {x.Count}/{inspected}"));
        if (missingDenominator) text += " (inspection incomplete; denominator unavailable)";
        else if (inspected == 0) text = incomplete ? "No QC (inspection incomplete)" : "No QC";
        else if (incomplete) text += (text.Length > 0 ? "; " : "") + "Inspection incomplete";
        return (inspected > 0 ? inspected : null, text);
    }
}
