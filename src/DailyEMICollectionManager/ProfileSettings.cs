using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Markup;

namespace DailyEMICollectionManager;

public partial class MainWindow
{
    private sealed record Palette(Brush Background, Brush Surface, Brush AlternateRow, Brush Ink, Brush Muted,
        Brush Accent, Brush Sidebar, Brush NavigationSelection, Brush Divider);

    private static readonly Palette Light = new(Brush("#F2F5F3"), Brush("#FFFFFF"), Brush("#F3F8F6"),
        Brush("#182B30"), Brush("#466360"), Brush("#17685B"), Brush("#143E39"), Brush("#D5EEEA"), Brush("#D5E0DC"));
    private static readonly Palette Dark = new(Brush("#111B1D"), Brush("#1B292B"), Brush("#213133"),
        Brush("#F0F7F5"), Brush("#B8CDC8"), Brush("#82DEC2"), Brush("#102624"), Brush("#31524B"), Brush("#38534F"));

    private Palette palette = Light;
    private ViewPreferences viewPreferences = ViewPreferences.Default;
    private static readonly string[] DateFormats = ["dd/MM/yyyy", "MM/dd/yyyy", "yyyy-MM-dd"];

    private XmlLanguage DatePickerLanguage => XmlLanguage.GetLanguage(viewPreferences.DateFormat switch
    {
        "MM/dd/yyyy" => "en-US",
        "yyyy-MM-dd" => "sv-SE",
        _ => "en-GB"
    });

    private string DisplayDate(DateOnly date) => date.ToString(viewPreferences.DateFormat, DisplayCulture);
    private string DisplayTime(DateTimeOffset time) => time.ToString(viewPreferences.Use24Hour ? "HH:mm" : "h:mm tt", DisplayCulture);

    private void ShowProfileSettings(DockPanel panel)
    {
        var settings = new StackPanel { MaxWidth = 370, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(settings);
        settings.Children.Add(Text("Your preferences are saved for this account.", 14, Muted));
        var languages = Field(settings, "Language", LanguageOptions());
        var appearance = Field(settings, "Appearance", new ComboBox
        {
            ItemsSource = new[] { T("Light mode"), T("Dark mode") },
            SelectedIndex = Store.ProfilePreferences.DarkMode ? 1 : 0
        });
        var dates = Field(settings, "Date format", new ComboBox { ItemsSource = DateFormats,
            SelectedIndex = Array.IndexOf(DateFormats, viewPreferences.DateFormat) });
        var time = Field(settings, "Time format", new ComboBox
        {
            ItemsSource = new[] { T("12-hour clock"), T("24-hour clock") }, SelectedIndex = viewPreferences.Use24Hour ? 1 : 0
        });
        Actions(settings).Children.Add(Button("Save preferences", () =>
            SaveProfilePreferences(new ViewPreferences(languages.SelectedIndex == 1 ? "gu" : "en",
                appearance.SelectedIndex == 1, DateFormats[dates.SelectedIndex], time.SelectedIndex == 1)), true));
        var actions = Actions(settings);
        actions.Children.Add(Button("Change password", ChangePassword));
        actions.Children.Add(Button("Custom fields", () => EditModuleFields("Profile Settings", DataStore.RecordKey(Store.RequireUser().Id))));
        if (Store.RequireUser().IsAdmin)
            actions.Children.Add(Button("Custom field settings", ManageFields));
    }

    private void SaveProfilePreferences(ViewPreferences preferences)
    {
        Store.SavePreferences(preferences);
        ApplyPreferences(preferences);
        RenderWorkspace();
    }

    private void ApplyPreferences(ViewPreferences preferences)
    {
        viewPreferences = preferences;
        palette = preferences.DarkMode ? Dark : Light;
        Background = palette.Background;
        Foreground = palette.Ink;
        ApplyLanguage(preferences.Language);
#pragma warning disable WPF0001 // WPF exposes runtime Fluent theme switching through ThemeMode.
        var mode = preferences.DarkMode ? System.Windows.ThemeMode.Dark : System.Windows.ThemeMode.Light;
        if (Application.Current.ThemeMode != mode) Application.Current.ThemeMode = mode;
#pragma warning restore WPF0001
    }

    private void ConfigureGrid(DataGrid grid)
    {
        grid.Background = palette.Surface;
        grid.BorderBrush = palette.Divider;
        grid.RowBackground = palette.Surface;
        grid.AlternatingRowBackground = palette.AlternateRow;
        if (double.IsNaN(grid.RowHeight)) grid.RowHeight = 36;
        grid.ColumnHeaderHeight = 38;
        grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.GridLinesVisibility = DataGridGridLinesVisibility.None;
        grid.CanUserAddRows = false;
        grid.IsReadOnly = true;
        grid.SelectionMode = DataGridSelectionMode.Single;
    }
}
