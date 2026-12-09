using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace DailyEMICollectionManager;

public partial class MainWindow
{
    private void ExportReport(ReportSection[] report)
    {
        var save = new SaveFileDialog { Title = T("Export to Excel"), Filter = T("Excel workbook (*.xlsx)|*.xlsx"),
            DefaultExt = ".xlsx", FileName = $"customer-report-{Today:yyyy-MM-dd}.xlsx" };
        if (save.ShowDialog(this) == true)
            ExcelReport.Save(save.FileName, report, currency, T, DisplayValue);
    }

    private void PrintReport(ReportSection[] report, DateOnly from, DateOnly through)
    {
        var printer = new PrintDialog();
        if (printer.ShowDialog() != true) return;
        var document = new FlowDocument { PagePadding = new Thickness(25), FontFamily = FontFamily, Language = Language,
            FontSize = 10, ColumnWidth = printer.PrintableAreaWidth };
        document.Blocks.Add(new Paragraph(new Run(T("All Customer Report"))) { FontSize = 19, FontWeight = FontWeights.Bold });
        document.Blocks.Add(new Paragraph(new Run(Format("Payments {0} to {1} · Balances through {1}",
            DataStore.Iso(from), DataStore.Iso(through)))));
        foreach (var item in report)
        {
            document.Blocks.Add(new Paragraph(new Run(T(item.Name))) { FontSize = 14, FontWeight = FontWeights.Bold, KeepWithNext = true });
            var table = new System.Windows.Documents.Table { CellSpacing = 0 };
            foreach (var _ in item.Headers) table.Columns.Add(new TableColumn());
            var group = new TableRowGroup();
            group.Rows.Add(PrintRow(item.Headers.Select(T), true));
            foreach (var row in item.Rows)
                group.Rows.Add(PrintRow(row.Select((value, i) =>
                    value is long amount && item.MoneyColumns.Contains(i) ? currency.Format(amount) : DisplayValue(item.Headers[i], value))));
            table.RowGroups.Add(group);
            document.Blocks.Add(table);
        }
        var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.PageSize = new Size(printer.PrintableAreaWidth, printer.PrintableAreaHeight);
        printer.PrintDocument(paginator, T("All Customer Report"));
    }

    private static TableRow PrintRow(IEnumerable<string> values, bool heading = false)
    {
        var row = new TableRow();
        foreach (var value in values)
            row.Cells.Add(new TableCell(new Paragraph(new Run(value)) { Margin = new Thickness(0) })
            {
                Padding = new Thickness(3), FontWeight = heading ? FontWeights.Bold : FontWeights.Normal,
                BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0, 0, 0, 0.5)
            });
        return row;
    }
}
