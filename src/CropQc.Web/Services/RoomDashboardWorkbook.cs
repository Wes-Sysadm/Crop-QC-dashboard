using System.Globalization;
using System.Xml.Linq;
using CropQc.Shared.Time;
using CropQc.Web.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace CropQc.Web.Services;

// Stateless presentation of the dashboard's calculated snapshot; no database or QC arithmetic here.
public static class RoomDashboardWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const uint TextStyle = 0, HeaderStyle = 1, TitleStyle = 2, IntegerStyle = 3, DecimalStyle = 4, PercentStyle = 5, DateStyle = 6;
    private static readonly IBusinessTimeService Time = new PacificBusinessTimeService(new SystemClock());
    private sealed record Value(object? Data, uint Style = TextStyle);
    private sealed record Chart(string Title, int FirstRow, IReadOnlyList<RoomQualitySizePoint> Points);
    private static Value N(object? value) => new(value, IntegerStyle);
    private static Value D(decimal? value) => new(value, DecimalStyle);
    private static Value P(decimal? percent) => new(percent / 100m, PercentStyle);
    private static Value T(DateTimeOffset? date) => new(date is null ? null : Time.ToPacific(date.Value).DateTime, DateStyle);
    private static Value S(string? value) => new(value);
    private static string Organic(bool? organic) => organic switch { true => "Organic", false => "Conventional", _ => "Unknown" };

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
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook, true))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Workbook(new Sheets());
            workbook.AddNewPart<WorkbookStylesPart>().Stylesheet = Styles();
            var summaryHeaders = new[] { "Facility", "Location group", "Room code", "Room name", "Status", "Seal status", "Seal effective (Pacific)", "Sealed by", "Current bins", "Capacity bins", "Full %", "Current grower lots", "Variety composition (full room)", "Organic bins", "Conventional bins", "Unknown organic bins", "Organic %", "QC represented bins", "QC missing bins", "QC coverage %", "Receiving starch", "Starch represented bins", "Starch missing bins", "Valid receiving starch readings", "Receiving pressure (lb)", "Receiving pressure represented bins", "Receiving pressure missing bins", "Latest pressure (lb)", "Latest pressure date (Pacific)", "Latest pressure represented bins", "Latest pressure missing bins", "30-day pressure change (lb)", "Pressure change represented bins", "Pressure change missing bins", "Latest pressure SD (lb)", "Pressure SD represented bins", "Pressure readings", "Last sample (Pacific)", "Latest QC source", "Attention reason", "Quality flags", "Weakest lot", "Weakest lot reason", "Size represented bins", "Size missing bins", "Valid size measurements", "Size samples", "Entered fruit readings", "Room ID" };
            AddSheet(workbook, "Room Summary", snapshot, summaryHeaders, snapshot.Rooms.Select(r => new[] {
                S(r.Facility), S(r.LocationGroup), S(r.RoomCode), S(r.RoomName), S(r.Status), S(r.IsSealed ? "Sealed" : r.IsSealScheduled ? "Scheduled" : "Unsealed"), T(r.SealedAt), S(r.SealedBy),
                N(r.CurrentBinsCount), N(r.RoomCapacityBins > 0 ? r.RoomCapacityBins : null), P(r.PercentFull), N(r.CurrentLotsCount),
                S(string.Join("; ", r.VarietyColorSegments.Select(v => $"{v.VarietyName} / {v.IdentityLabel}: {v.CurrentBins:N0} bins"))),
                N(r.OrganicBins), N(r.ConventionalBins), N(r.UnknownOrganicStatusBins), P(r.OrganicPercent), N(r.QcRepresentedBins), N(r.QcMissingBins), P(r.QcCoveragePercent),
                D(r.QualityProfile.ReceivingStarch), N(r.QualityProfile.StarchRepresentedBins), N(r.QualityProfile.StarchMissingBins), N(r.QualityProfile.StarchReadingCount),
                D(r.AveragePressureLbs), N(r.ReceivingPressureRepresentedBins), N(r.ReceivingPressureMissingBins), D(r.LatestPressureLbs), T(r.LatestPressureDate), N(r.LatestPressureRepresentedBins), N(r.LatestPressureMissingBins),
                D(r.MonthOverMonthPressureChangeLbs), N(r.PressureChangeRepresentedBins), N(r.PressureChangeMissingBins), D(r.PressureStdDevLbs), N(r.PressureStandardDeviationRepresentedBins), N(r.PressureReadingCount),
                T(r.LastSampleDate), S(r.LatestQcSource), S(r.RankingReason), S(string.Join("; ", r.ReviewFlags)), S(r.WeakestLotLabel), S(r.WeakestLotReason),
                N(r.QualityProfile.SizeRepresentedBins), N(r.QualityProfile.SizeMissingBins), N(r.QualityProfile.ValidSizeFruitCount), N(r.QualityProfile.SizeSampleCount), N(r.QualityProfile.EnteredFruitCount), N(r.RoomId)
            }));
            var lotHeaders = new[] { "Facility", "Location group", "Room code", "Grower", "Grower number", "Lot", "Canonical variety", "Production type", "Organic identity", "Current bins", "First received (Pacific)", "Latest QC (Pacific)", "Receiving pressure (lb)", "Receiving starch", "Size represented bins", "Size missing bins", "Valid size measurements", "Size samples", "Entered fruit readings", "Starch represented bins", "Starch missing bins", "Valid receiving starch readings", "Missing-data indicators", "Existing pressure (lb)", "Pressure SD (lb)", "Pressure change (lb)", "Defect indicators", "Grade indicators", "Review flags", "Inventory status", "QC source", "Crop year", "Grower lot ID", "Fruit profile ID", "Room ID", "Inventory identity" };
            AddSheet(workbook, "Grower-Lot Details", snapshot, lotHeaders, snapshot.Lots.Select(item =>
            {
                var l = item.Lot; var q = l.QualityProfile;
                return new[] { S(l.Facility), S(l.LocationGroup), S(l.RoomCode), S(l.GrowerName), S(l.GrowerNumber), S(l.LotCode), S(l.CanonicalVarietyName), S(l.ProductionType), S(Organic(l.IsOrganic)), N(l.CurrentBins),
                    T(l.FirstReceivedAt), T(l.LastSampleDate), D(item.ReceivingPressureLbs), D(q.ReceivingStarch), N(q.SizeRepresentedBins), N(q.SizeMissingBins), N(q.ValidSizeFruitCount), N(q.SizeSampleCount), N(q.EnteredFruitCount),
                    N(q.StarchRepresentedBins), N(q.StarchMissingBins), N(q.StarchReadingCount), S(Missing(q)), D(l.AveragePressureLbs), D(l.PressureStdDevLbs), D(l.MonthOverMonthPressureChangeLbs),
                    S(l.DefectSummary), S(l.GradeSummary), S(string.Join("; ", l.ReviewFlags)), S(l.InventoryStatus), S(l.LatestQcSource), N(l.CropYear), N(l.GrowerLotId), N(l.FruitProfileId), N(l.RoomId), S(l.InventoryKey) };
            }));

            var sizeRows = new List<Value[]>();
            var starchRows = new List<Value[]>();
            var charts = new List<Chart>();
            var lotCharts = 0;
            foreach (var r in snapshot.Rooms)
            {
                Profile("Room aggregate", r.Facility, r.RoomCode, "", "", "", "Full room", r.QualityProfile, r.RoomId.ToString(CultureInfo.InvariantCulture), true);
                foreach (var item in snapshot.Lots.Where(x => x.Lot.RoomId == r.RoomId))
                {
                    var l = item.Lot;
                    Profile("Grower lot", l.Facility, l.RoomCode, l.GrowerName, l.GrowerNumber, l.LotCode,
                        $"{l.CanonicalVarietyName} / {l.ProductionType} / {Organic(l.IsOrganic)}", l.QualityProfile,
                        $"{l.CropYear}|{l.GrowerLotId}|{l.FruitProfileId}|{l.InventoryKey}", false);
                }
            }
            var sizeSheet = AddSheet(workbook, "Size Distributions", snapshot,
                ["Level", "Facility", "Room", "Grower", "Grower number", "Lot", "Variety / production / organic", "Box-count class", "Represented fruit %", "Measured fruit evidence", "Current bins", "Size represented bins", "Size missing bins", "Valid size measurements", "Size samples", "Entered fruit readings", "Canonical identity"], sizeRows);
            AddSheet(workbook, "Receiving Starch", snapshot,
                ["Level", "Facility", "Room", "Grower", "Grower number", "Lot", "Variety / production / organic", "Receiving starch", "Current bins", "Starch represented bins", "Starch missing bins", "Valid receiving readings", "Canonical identity"], starchRows);
            if (charts.Count > 0) AddCharts(sizeSheet, charts);
            workbook.Workbook.Save();

            void Profile(string level, string facility, string room, string grower, string number, string lot, string identity,
                RoomQualityProfileViewModel q, string key, bool aggregate)
            {
                var firstRow = sizeRows.Count + 7;
                foreach (var point in q.Sizes)
                    sizeRows.Add([S(level), S(facility), S(room), S(grower), S(number), S(lot), S(identity), N(point.Size), P(point.Percentage), N(point.MeasuredFruitCount), N(q.CurrentBins), N(q.SizeRepresentedBins), N(q.SizeMissingBins), N(q.ValidSizeFruitCount), N(q.SizeSampleCount), N(q.EnteredFruitCount), S(key)]);
                if (q.Sizes.Count == 0)
                    sizeRows.Add([S(level), S(facility), S(room), S(grower), S(number), S(lot), S(identity), S("No sample data"), D(null), N(0), N(q.CurrentBins), N(q.SizeRepresentedBins), N(q.SizeMissingBins), N(q.ValidSizeFruitCount), N(q.SizeSampleCount), N(q.EnteredFruitCount), S(key)]);
                starchRows.Add([S(level), S(facility), S(room), S(grower), S(number), S(lot), S(identity), D(q.ReceivingStarch), N(q.CurrentBins), N(q.StarchRepresentedBins), N(q.StarchMissingBins), N(q.StarchReadingCount), S(key)]);
                // Keep large room workbooks readable: full tables for every lot, charts for six sampled lots.
                if (snapshot.Scope == RoomExportScope.Room && q.Sizes.Count > 0 && (aggregate || lotCharts < 6))
                {
                    charts.Add(new(aggregate ? $"{facility} / {room} — represented fruit" : $"{number} / {lot} — {identity}", firstRow, q.Sizes));
                    if (!aggregate) lotCharts++;
                }
            }
        }
        return stream.ToArray();
    }

    private static string Missing(RoomQualityProfileViewModel q) =>
        q.SizeMissingBins == 0 && q.StarchMissingBins == 0 ? "None" :
        string.Join("; ", new[] { q.SizeMissingBins > 0 ? "Missing size data" : null, q.StarchMissingBins > 0 ? "Missing receiving starch" : null }.Where(x => x is not null));

    private static WorksheetPart AddSheet(WorkbookPart book, string name, RoomDashboardExportSnapshot snapshot, string[] headers, IEnumerable<Value[]> rows)
    {
        var part = book.AddNewPart<WorksheetPart>();
        var sheet = new Worksheet();
        sheet.Append(new SheetViews(new SheetView(new Pane { HorizontalSplit = 3, VerticalSplit = 6, TopLeftCell = "D7", ActivePane = PaneValues.BottomRight, State = PaneStateValues.Frozen }) { WorkbookViewId = 0, ShowGridLines = false }));
        var columns = new Columns();
        for (uint i = 1; i <= headers.Length; i++) columns.Append(new Column { Min = i, Max = i, Width = headers[i - 1].Contains("identity", StringComparison.OrdinalIgnoreCase) || headers[i - 1].Contains("composition") ? 42 : 23, CustomWidth = true });
        sheet.Append(columns);
        var data = new SheetData();
        sheet.Append(data);
        AddRow([new($"Crop QC | {name}", TitleStyle)], 28);
        AddRow([S($"As of {Time.FormatPacific(snapshot.AsOfUtc, "yyyy-MM-dd HH:mm:ss")} | UTC {snapshot.AsOfUtc:yyyy-MM-dd HH:mm:ss} | Dates below are Pacific time")], 22);
        AddRow([S($"Scope: {snapshot.Scope} | Facility: {snapshot.Filter.Facility}; EBS location: {snapshot.Filter.EbsLocation}; variety: {(snapshot.Filter.Variety.Length == 0 ? "All" : snapshot.Filter.Variety)}; room status: {snapshot.Filter.RoomStatus}")], 30);
        AddRow([S("QC follows lot identity as statistical attribution, not exact sample-to-bin ancestry. Percentages describe represented fruit; evidence counts are measurements, not fruit in storage. Missing measurements: No data. Single-room charts: aggregate and first six sampled lots; all profiles are tabulated.")], 44);
        AddRow([S(snapshot.Rooms.Count == 0 ? "No rooms match the applied filters." : $"{snapshot.Rooms.Count:N0} room(s) | {snapshot.Lots.Count:N0} current lot row(s) | Reporting snapshot; no inventory changes")], 22);
        AddRow(headers.Select(x => new Value(x, HeaderStyle)).ToArray(), 46);
        foreach (var row in rows) AddRow(row, 34);
        sheet.Append(new AutoFilter { Reference = $"A6:{ColumnName(headers.Length)}{Math.Max(6, data.ChildElements.Count)}" });
        var merges = new MergeCells();
        for (var i = 1; i <= 5; i++) merges.Append(new MergeCell { Reference = $"A{i}:{ColumnName(Math.Min(12, headers.Length))}{i}" });
        sheet.Append(merges);
        sheet.Append(new PageMargins { Left = .25, Right = .25, Top = .5, Bottom = .5, Header = .2, Footer = .2 });
        part.Worksheet = sheet;
        var sheets = book.Workbook.GetFirstChild<Sheets>()!;
        sheets.Append(new Sheet { Name = name, SheetId = (uint)sheets.ChildElements.Count + 1, Id = book.GetIdOfPart(part) });
        return part;

        void AddRow(Value[] values, double height)
        {
            var rowIndex = (uint)data.ChildElements.Count + 1;
            var row = new Row { RowIndex = rowIndex, Height = height, CustomHeight = true };
            for (var i = 0; i < values.Length; i++)
            {
                var v = values[i];
                var cell = new Cell { CellReference = $"{ColumnName(i + 1)}{rowIndex}", StyleIndex = v.Style };
                if (v.Data is DateTime date) { cell.DataType = CellValues.Number; cell.CellValue = new(date.ToOADate().ToString("R", CultureInfo.InvariantCulture)); }
                else if (v.Data is int or long or decimal or double) { cell.DataType = CellValues.Number; cell.CellValue = new(Convert.ToString(v.Data, CultureInfo.InvariantCulture)!); }
                else { cell.DataType = CellValues.InlineString; cell.InlineString = new InlineString(new Text(Clean(v.Data?.ToString() ?? "No data")) { Space = SpaceProcessingModeValues.Preserve }); }
                row.Append(cell);
            }
            data.Append(row);
        }
    }

    private static string Clean(string value) => new(value.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').Take(32767).ToArray());
    private static string ColumnName(int n)
    {
        var result = "";
        while (n > 0) { n--; result = (char)('A' + n % 26) + result; n /= 26; }
        return result;
    }

    private static Stylesheet Styles()
    {
        var formats = new NumberingFormats(new NumberingFormat { NumberFormatId = 164, FormatCode = "yyyy-mm-dd hh:mm" });
        var fonts = new Fonts(new Font(new FontSize { Val = 11 }, new FontName { Val = "Aptos" }),
            new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FFFFFFFF" }, new FontName { Val = "Aptos" }),
            new Font(new Bold(), new FontSize { Val = 20 }, new Color { Rgb = "FF173650" }, new FontName { Val = "Aptos" }));
        var fills = new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
            new Fill(new PatternFill(new ForegroundColor { Rgb = "FF173650" }, new BackgroundColor { Indexed = 64 }) { PatternType = PatternValues.Solid }));
        var borders = new Borders(new Border());
        CellFormat Format(uint font, uint fill, uint number) => new(new Alignment { Vertical = VerticalAlignmentValues.Center, WrapText = true }) { FontId = font, FillId = fill, BorderId = 0, NumberFormatId = number, ApplyAlignment = true, ApplyNumberFormat = true };
        return new Stylesheet(formats, fonts, fills, borders, new CellStyleFormats(new CellFormat()),
            new CellFormats(Format(0, 0, 0), Format(1, 2, 0), Format(2, 0, 0), Format(0, 0, 3), Format(0, 0, 4), Format(0, 0, 10), Format(0, 0, 164)),
            new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }));
    }

    private static void AddCharts(WorksheetPart sheet, IReadOnlyList<Chart> charts)
    {
        XNamespace c = "http://schemas.openxmlformats.org/drawingml/2006/chart", a = "http://schemas.openxmlformats.org/drawingml/2006/main",
            xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing", r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var drawing = sheet.AddNewPart<DrawingsPart>();
        var anchors = new XElement(xdr + "wsDr");
        for (var i = 0; i < charts.Count; i++)
        {
            var chart = charts[i];
            var part = drawing.AddNewPart<ChartPart>();
            XElement Val(string tag, object value) => new(c + tag, new XAttribute("val", value));
            XElement Reference(string column, bool percentages)
            {
                var cache = new XElement(c + "numCache", new XElement(c + "formatCode", percentages ? "0.00%" : "0"), Val("ptCount", chart.Points.Count));
                for (var j = 0; j < chart.Points.Count; j++) cache.Add(new XElement(c + "pt", new XAttribute("idx", j),
                    new XElement(c + "v", (percentages ? chart.Points[j].Percentage / 100m : chart.Points[j].Size).ToString(CultureInfo.InvariantCulture))));
                return new XElement(c + "numRef", new XElement(c + "f", $"'Size Distributions'!${column}${chart.FirstRow}:${column}${chart.FirstRow + chart.Points.Count - 1}"), cache);
            }
            var chartXml = new XElement(c + "chartSpace", new XAttribute(XNamespace.Xmlns + "c", c), new XAttribute(XNamespace.Xmlns + "a", a), Val("lang", "en-US"),
                new XElement(c + "chart",
                    new XElement(c + "title", new XElement(c + "tx", new XElement(c + "rich", new XElement(a + "bodyPr"), new XElement(a + "lstStyle"), new XElement(a + "p", new XElement(a + "r", new XElement(a + "t", Clean(chart.Title)))))), new XElement(c + "layout"), Val("overlay", 0)),
                    new XElement(c + "plotArea", new XElement(c + "layout"),
                        new XElement(c + "barChart", Val("barDir", "col"), Val("grouping", "clustered"),
                            new XElement(c + "ser", Val("idx", 0), Val("order", 0), new XElement(c + "tx", new XElement(c + "v", "Represented fruit %")),
                                new XElement(c + "cat", Reference("H", false)), new XElement(c + "val", Reference("I", true))), Val("axId", 1), Val("axId", 2)),
                        new XElement(c + "catAx", Val("axId", 1), new XElement(c + "scaling", Val("orientation", "minMax")), Val("axPos", "b"), Val("tickLblPos", "nextTo"), Val("crossAx", 2), Val("crosses", "autoZero"), Val("auto", 1), Val("lblAlgn", "ctr"), Val("lblOffset", 100)),
                        new XElement(c + "valAx", Val("axId", 2), new XElement(c + "scaling", Val("orientation", "minMax"), Val("max", 1), Val("min", 0)), Val("axPos", "l"),
                            new XElement(c + "numFmt", new XAttribute("formatCode", "0%"), new XAttribute("sourceLinked", 0)), Val("tickLblPos", "nextTo"), Val("crossAx", 1), Val("crosses", "autoZero"), Val("crossBetween", "between"))), Val("plotVisOnly", 1)));
            using (var output = part.GetStream()) chartXml.Save(output);
            XElement Marker(string name, int col, int row) => new(xdr + name, new XElement(xdr + "col", col), new XElement(xdr + "colOff", 0), new XElement(xdr + "row", row), new XElement(xdr + "rowOff", 0));
            anchors.Add(new XElement(xdr + "twoCellAnchor", Marker("from", 18, 6 + i * 18), Marker("to", 27, 23 + i * 18),
                new XElement(xdr + "graphicFrame", new XAttribute("macro", ""), new XElement(xdr + "nvGraphicFramePr", new XElement(xdr + "cNvPr", new XAttribute("id", i + 1), new XAttribute("name", $"Size chart {i + 1}")), new XElement(xdr + "cNvGraphicFramePr")),
                    new XElement(xdr + "xfrm", new XElement(a + "off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(a + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
                    new XElement(a + "graphic", new XElement(a + "graphicData", new XAttribute("uri", c.NamespaceName), new XElement(c + "chart", new XAttribute(r + "id", drawing.GetIdOfPart(part)))))), new XElement(xdr + "clientData")));
        }
        using (var output = drawing.GetStream()) anchors.Save(output);
        sheet.Worksheet.Append(new Drawing { Id = sheet.GetIdOfPart(drawing) });
    }
}
