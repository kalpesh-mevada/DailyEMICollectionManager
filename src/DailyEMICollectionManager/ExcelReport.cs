using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace DailyEMICollectionManager;

internal static class ExcelReport
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace DocRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static void Save(string path, IReadOnlyList<ReportSection> sections, BusinessCurrency currency, Func<string, string> translate,
        Func<string, object?, string> display)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var entries = sections.Select((section, index) => (section, index: index + 1)).ToList();
        Write(zip, "[Content_Types].xml", new XElement(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType",
                "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Content("xl/workbook.xml", "sheet.main"),
            Content("xl/styles.xml", "styles"),
            entries.Select(entry => Content($"xl/worksheets/sheet{entry.index}.xml", "worksheet"))));
        Write(zip, "_rels/.rels", new XElement(Rel + "Relationships", Relationship("rId1", "officeDocument", "xl/workbook.xml")));
        Write(zip, "xl/_rels/workbook.xml.rels", new XElement(Rel + "Relationships",
            entries.Select(entry => Relationship($"rId{entry.index}", "worksheet", $"worksheets/sheet{entry.index}.xml")),
            Relationship($"rId{entries.Count + 1}", "styles", "styles.xml")));
        Write(zip, "xl/workbook.xml", new XElement(Sheet + "workbook",
            new XAttribute(XNamespace.Xmlns + "r", DocRel), new XElement(Sheet + "sheets", entries.Select(entry =>
                new XElement(Sheet + "sheet", new XAttribute("name", translate(entry.section.Name)),
                    new XAttribute("sheetId", entry.index), new XAttribute(DocRel + "id", $"rId{entry.index}"))))));
        var styles = XElement.Parse($"""
            <styleSheet xmlns="{Sheet}">
             <numFmts count="1"><numFmt numFmtId="164"/></numFmts>
             <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font>
              <font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
             <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
             <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
             <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
             <cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
              <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
              <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs>
             <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """);
        styles.Element(Sheet + "numFmts")!.Element(Sheet + "numFmt")!.SetAttributeValue("formatCode", currency.ExcelFormat);
        Write(zip, "xl/styles.xml", styles);
        foreach (var entry in entries)
        {
            var section = entry.section;
            Write(zip, $"xl/worksheets/sheet{entry.index}.xml", new XElement(Sheet + "worksheet",
                new XElement(Sheet + "cols", new XElement(Sheet + "col", new XAttribute("min", 1),
                    new XAttribute("max", section.Headers.Length), new XAttribute("width", 21), new XAttribute("customWidth", 1))),
                new XElement(Sheet + "sheetData",
                    new XElement(Sheet + "row", section.Headers.Select(header => TextCell(translate(header), 2))),
                    section.Rows.Select(row => new XElement(Sheet + "row", row.Select((value, index) =>
                    {
                        if (value is not long number) return TextCell(display(section.Headers[index], value), 0);
                        bool money = section.MoneyColumns.Contains(index);
                        return new XElement(Sheet + "c", new XAttribute("s", money ? 1 : 0),
                            new XElement(Sheet + "v", (money ? BusinessCurrency.MajorUnits(number) : number).ToString(CultureInfo.InvariantCulture)));
                    }))))));
        }
    }

    private static XElement Content(string name, string kind) => new(Types + "Override", new XAttribute("PartName", "/" + name),
        new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.spreadsheetml.{kind}+xml"));

    private static XElement Relationship(string id, string kind, string target) => new(Rel + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", DocRel.NamespaceName + "/" + kind), new XAttribute("Target", target));

    private static XElement TextCell(string value, int style) => new(Sheet + "c", new XAttribute("s", style),
        new XAttribute("t", "inlineStr"), new XElement(Sheet + "is", new XElement(Sheet + "t",
            new XAttribute(XNamespace.Xml + "space", "preserve"), value)));

    private static void Write(ZipArchive zip, string name, XElement element)
    {
        using var stream = zip.CreateEntry(name).Open();
        using var writer = XmlWriter.Create(stream);
        element.Save(writer);
    }
}
