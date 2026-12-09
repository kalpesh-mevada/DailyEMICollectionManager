using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyEMICollectionManager;

// The Backup & Restore screen and its dialogs. The work itself is done by BackupService, which never blocks this thread.
public partial class MainWindow
{
    private const string BackupSection = "Backup & Restore";
    private static readonly HttpClient CloudHttp = new() { Timeout = TimeSpan.FromMinutes(10) };
    private BackupService? cloud;
    private NetworkAvailabilityChangedEventHandler? networkHandler;
    private Border? backupBanner;
    private TextBlock? backupBannerText;
    private Button? backupBannerButton;
    private Button? syncNowButton;
    private (string Text, bool Good, DateTime Until)? bannerNotice;

    private BackupService Cloud => cloud ?? throw new InvalidOperationException("The data folder is unavailable.");

    private void StartCloud()
    {
        if (cloud is not null) return;
        var client = GoogleClientConfig.Load(AppContext.BaseDirectory, dataPath);
        cloud = new BackupService(Path.Combine(dataPath, "Cloud"), Store.SnapshotTo, CloudHttp, GoogleEndpoints.Production, client,
            revision: Store.BackupRevision);
        cloud.Changed += () => Dispatcher.BeginInvoke(new Action(OnCloudChanged));
        cloud.Notice += notice => Dispatcher.BeginInvoke(new Action(() => OnCloudNotice(notice)));
        networkHandler = (_, e) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (e.IsAvailable) cloud?.NetworkRestored();
            CloudTick();
        }));
        NetworkChange.NetworkAvailabilityChanged += networkHandler;
    }

    private void StopCloud()
    {
        if (networkHandler is not null) NetworkChange.NetworkAvailabilityChanged -= networkHandler;
        cloud?.Dispose();
        cloud = null;
    }

    private void CloudTick()
    {
        if (cloud is null || store is null) return;
        _ = cloud.TickAsync();
        UpdateBackupBanner();
        UpdateSyncAvailability();
    }

    private void OnCloudChanged()
    {
        if (store?.CurrentUser is not { IsAdmin: true }) return;
        UpdateBackupBanner();
        if (section == BackupSection && OwnedWindows.Count == 0) Safe(RenderWorkspace);
    }

    private void OnCloudNotice(BackupNotice notice)
    {
        if (store?.CurrentUser is not { IsAdmin: true }) return;
        var time = DisplayTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, BackupService.Zone));
        bannerNotice = notice.Code switch
        {
            "Uploaded" => (Format("Online backup completed at {0}.", time), true, DateTime.UtcNow.AddSeconds(30)),
            "Restored" => (T("Backup restored from Google Drive."), true, DateTime.UtcNow.AddSeconds(30)),
            "Offline" or "Pending" => (T("The online backup is waiting for the internet. It will upload automatically."), false, DateTime.UtcNow.AddMinutes(2)),
            "Failed" or "LocalFailed" or "KeyMissing" => (Format("The online backup failed. {0}", T(notice.Detail)), false, DateTime.UtcNow.AddMinutes(5)),
            _ => null
        };
        UpdateBackupBanner();
    }

    private void BuildBackupBanner(DockPanel content, User user)
    {
        backupBanner = null;
        backupBannerText = null;
        syncNowButton = null;
        if (!user.IsAdmin || cloud is null) return;
        backupBannerText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
        backupBannerButton = Button("Open Backup & Restore", () => Navigate(BackupSection));
        backupBannerButton.Margin = new Thickness(12, 0, 0, 0);
        var row = new DockPanel();
        DockPanel.SetDock(backupBannerButton, Dock.Right);
        row.Children.Add(backupBannerButton);
        row.Children.Add(backupBannerText);
        backupBanner = new Border { Child = row, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12),
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
        DockPanel.SetDock(backupBanner, Dock.Top);
        content.Children.Add(backupBanner);
        UpdateBackupBanner();
    }

    private void UpdateBackupBanner()
    {
        if (backupBanner is null || backupBannerText is null || backupBannerButton is null || cloud is null) return;
        string? text = null;
        bool good = false;
        if (bannerNotice is { } notice && notice.Until > DateTime.UtcNow) (text, good) = (notice.Text, notice.Good);
        else if (cloud.Status() is { Connected: true } status)
        {
            if (status.ReconnectNeeded) text = T("Google Drive needs to be connected again. Online backup is paused.");
            else if (status.Stale)
                text = T("Warning: the last successful online backup was more than 24 hours ago.") + (status.Pending > 0 ? " " + T("A backup is waiting to upload.") : "");
            else if (status.Pending > 0) text = T("A backup is waiting for the internet. It will upload automatically.");
        }
        backupBanner.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (text is null) return;
        backupBannerText.Text = text;
        backupBannerText.Foreground = Brush(good ? "#14532D" : "#4A2000");
        backupBanner.Background = Brush(good ? "#E6F4EA" : "#FFF4EC");
        backupBanner.BorderBrush = Brush(good ? "#2E7D32" : "#C24E00");
        backupBannerButton.Visibility = section == BackupSection ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- Backup & Restore screen -------------------------------------------------------------------------------

    private void ShowBackupRestore(DockPanel panel)
    {
        Store.RequireAdmin();
        var status = Cloud.Status();
        var boxes = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        boxes.Children.Add(StatusBox("Google Drive", !status.Configured ? T("Browser upload") :
            !status.Connected ? T("Not connected") : status.ReconnectNeeded ? T("Reconnect needed") : T("Connected")));
        if (status.Configured)
        {
            boxes.Children.Add(StatusBox("Google account", status.Connected && status.Email.Length > 0 ? status.Email : "—"));
            boxes.Children.Add(StatusBox("Last successful online backup", status.LastSuccess is { } last
                ? $"{LocalTime(last)} · {FormatSize(status.LastSuccessSize)}" : T("Never")));
            boxes.Children.Add(StatusBox("Next scheduled backup", status.Next is { } next ? LocalTime(next) : status.Connected ? T("Off") : "—"));
            boxes.Children.Add(StatusBox("Last result", ResultText(status.LastResult)));
        }
        DockPanel.SetDock(boxes, Dock.Top);
        panel.Children.Add(boxes);
        if (status.Stale) AddNote(panel, "Warning: the last successful online backup was more than 24 hours ago.", true);
        if (status.LastError.Length > 0 && status.Connected) AddNote(panel, status.LastError, false);
        if (!status.Configured)
        {
            AddNote(panel, "This installation uses browser uploads. The app saves an encrypted copy for you to upload in Google Drive.", false);
            syncNowButton = Button("Sync to Google", () => RunAsync(SetUpAndSyncAsync), true);
            Toolbar(panel, syncNowButton, Button("Upload backup in browser", () => RunAsync(BackupThroughBrowserAsync)),
                Button("Restore from Google Drive", () => RunAsync(() => RestoreFromDriveAsync(false))));
        }
        else
        {
            AddNote(panel, status.Connected && !status.ReconnectNeeded
                ? "Sync Now uploads an encrypted backup directly to Daily EMI Collector Manager Backup in Google Drive."
                : "Select Sync Now to sign in with Google in your browser and upload your backup.", false);
            syncNowButton = Button("Sync Now", () => RunAsync(SyncGoogleAsync), true);
            if (status.Connected && !status.ReconnectNeeded)
                Toolbar(panel, syncNowButton, Button("Change Google account", () => RunAsync(ConnectGoogleAsync)),
                    Button("Disconnect Google Drive", () => RunAsync(DisconnectGoogleAsync)));
            else
                Toolbar(panel, syncNowButton, Button("Restore from Google Drive", () => RunAsync(() => RestoreFromDriveAsync(false))));
        }
        UpdateSyncAvailability();
        var tools = new List<Button> { Button("Restore Backup", RestoreBackup),
            Button("Open local backups", () => Process.Start(new ProcessStartInfo(Cloud.LocalBackupFolder) { UseShellExecute = true })),
            status.Configured && status.Connected && !status.ReconnectNeeded
                ? Button("Open Google backup folder", () => RunAsync(OpenGoogleBackupFolderAsync))
                : Button("Open Google Drive", () => RunAsync(OpenDriveAsync)) };
        if (status.Configured) tools.Add(Button("Backup settings", BackupSettings));
        if (status.Configured && status.Connected && !status.ReconnectNeeded)
        {
            tools.Insert(0, Button("Restore from Google Drive", () => RunAsync(() => RestoreFromDriveAsync(false))));
            tools.Insert(1, Button("Download from Google Drive", () => RunAsync(() => RestoreFromDriveAsync(true))));
        }
        tools.Add(status.HasKey ? Button("Show recovery key", ShowRecoveryKeyAfterPassword) : Button("Create recovery key", CreateRecoveryKey));
        Toolbar(panel, tools.ToArray());

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = T("Backup History"), Content = Table(Cloud.History().Select(HistoryRow).ToList(),
            ["Date and time", "Type", "Local backup", "Google Drive upload", "Size", "Details"], [], search: true).View });
        tabs.Items.Add(new TabItem { Header = T("Activity log"), Content = Table(Cloud.Activity().Select(a => new object?[]
            { LocalTime(a.At), T(a.Event), a.Ok ? T("OK") : T("Problem"), T(a.Detail) }).ToList(),
            ["Date and time", "Event", "Result", "Details"], [], search: true).View });
        panel.Children.Add(tabs);
    }

    private object?[] HistoryRow(BackupRow row) => new object?[]
    {
        LocalTime(row.CreatedAt), T(row.Kind switch { "Manual" => "Manual", "Browser" => "Browser upload", _ => "Automatic" }),
        T(row.LocalStatus == "Verified" && !File.Exists(row.LocalPath) ? "Removed" : row.LocalStatus),
        UploadText(row.UploadStatus), row.Size > 0 ? FormatSize(row.Size) : "—",
        row.Error.Length > 0 ? T(row.Error) : row.FileName
    };

    private string UploadText(string status) => T(status switch
    {
        "Uploaded" => "Uploaded",
        "Uploading" => "Uploading",
        "Failed" => "Failed",
        "Browser" => "Managed in browser",
        "Superseded" => "Replaced by a newer backup",
        _ => "Waiting to upload"
    });

    private string ResultText(string result) => result == "None" ? "—" : UploadText(result);

    private void UpdateSyncAvailability()
    {
        if (syncNowButton is null || cloud is null) return;
        var status = cloud.Status();
        var network = cloud.NetworkAvailable;
        syncNowButton.IsEnabled = network && !status.Running;
        syncNowButton.ToolTip = !network ? T("Connect to the internet to sync.") : null;
        ToolTipService.SetShowOnDisabled(syncNowButton, true);
    }

    private Border StatusBox(string label, string value)
    {
        var body = new StackPanel();
        body.Children.Add(Text(label, 13, Muted, 0, true));
        body.Children.Add(RawText(value, 16, Ink, 4, true));
        return new Border { Background = palette.Surface, BorderBrush = palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), MinWidth = 150, MaxWidth = 300, Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 10, 8), Child = body };
    }

    private void AddNote(DockPanel panel, string text, bool warning)
    {
        var note = new Border { Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = Brush(warning ? "#FFF4EC" : "#EFF7F4"), BorderBrush = Brush(warning ? "#C24E00" : "#9CC5BB"),
            Child = new TextBlock { Text = T(text), TextWrapping = TextWrapping.Wrap, Foreground = Brush("#2B2B2B"), FontSize = 14 } };
        DockPanel.SetDock(note, Dock.Top);
        panel.Children.Add(note);
    }

    private string LocalTime(DateTimeOffset time)
    {
        var local = TimeZoneInfo.ConvertTime(time, BackupService.Zone);
        return $"{DisplayDate(DateOnly.FromDateTime(local.DateTime))}, {DisplayTime(local)}";
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1 << 30 => $"{bytes / (double)(1 << 30):0.0} GB",
        >= 1 << 20 => $"{bytes / (double)(1 << 20):0.0} MB",
        >= 1 << 10 => $"{bytes / (double)(1 << 10):0} KB",
        _ => $"{bytes} B"
    };

    // ---- Actions -----------------------------------------------------------------------------------------------

    private async void RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            MessageBox.Show(OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsActive) ?? this, UserMessage(error), T("Please check and try again"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RunAsync(Func<Task> action, Window owner)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            MessageBox.Show(owner, UserMessage(error), T("Please check and try again"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RequireCloudConfigured()
    {
        if (!Cloud.Configured)
            throw new InvalidOperationException("Use Open Google Drive to manage your backups in the browser.");
    }

    private static Task OpenBrowser(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("Google connections must use HTTPS.");
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private static Task OpenDriveAsync() => OpenBrowser(new Uri("https://drive.google.com/drive/my-drive"));

    private async Task OpenGoogleBackupFolderAsync()
    {
        var folderId = await Cloud.GetBackupFolderIdAsync();
        await OpenBrowser(new Uri($"https://drive.google.com/drive/folders/{Uri.EscapeDataString(folderId)}"));
    }

    /// <summary>Direct sync for an installation that has no Google sign-in file yet: ask for it once, keep it, then sign in and upload.</summary>
    private async Task SetUpAndSyncAsync()
    {
        Store.RequireAdmin();
        if (!Cloud.Configured)
        {
            var client = GoogleClientConfig.Load(AppContext.BaseDirectory, dataPath);
            if (client is null)
            {
                MessageBox.Show(this, T("To sync directly with Google Drive, choose the Google sign-in file (google-client.json) from your IT person. You only do this once on this PC."),
                    T("Sync to Google"), MessageBoxButton.OK, MessageBoxImage.Information);
                var picker = new OpenFileDialog { Title = T("Choose the Google sign-in file"), Filter = T("Google sign-in file (*.json)|*.json") };
                if (picker.ShowDialog(this) != true) return;
                client = GoogleClientConfig.LoadFile(picker.FileName)
                    ?? throw new InvalidOperationException("This is not a Google Desktop app sign-in file.");
                Directory.CreateDirectory(dataPath);
                File.Copy(picker.FileName, Path.Combine(dataPath, GoogleClientConfig.FileName), overwrite: true);
            }
            Cloud.UseClient(client);
            Store.RecordActivity("Google sign-in file added", "");
        }
        await SyncGoogleAsync();
        RenderWorkspace();
    }

    private async Task BackupThroughBrowserAsync()
    {
        Store.RequireAdmin();
        Store.EnsureBusinessId();
        if (Cloud.RecoveryKeyText() is null) ShowRecoveryKey(Cloud.CreateRecoveryKey(), mandatory: true);
        using var cancel = new CancellationTokenSource();
        string path;
        using (ShowWaiting("Preparing encrypted backup…", "The app is saving a copy of your records on this PC.", cancel, this, disableOwner: true))
            path = await Cloud.PrepareBrowserBackupAsync(cancel.Token);
        var form = Form("Back up to Google Drive", 620);
        form.Body.Children.Add(Text("Your encrypted backup is saved on this PC. Finish the upload in Google Drive.", 14, Ink, 10));
        Field(form.Body, "Backup file", new TextBox { Text = path, IsReadOnly = true });
        form.Body.Children.Add(Text("In Google Drive, open or create Daily EMI Collector Manager Backup, then choose New → File upload. Paste the copied path into File name and choose Open.",
            14, Ink, 10));
        var actions = Actions(form.Body);
        actions.Children.Add(Button("Copy path and open Google Drive", () => RunAsync(async () =>
        {
            Clipboard.SetText(path);
            await OpenDriveAsync();
        }, form.Window), true, form.Window));
        actions.Children.Add(Button("Done", form.Window.Close, owner: form.Window));
        form.Window.ShowDialog();
        RenderWorkspace();
    }

    private void RestoreThroughBrowser()
    {
        var form = Form("Restore from Google Drive", 560);
        form.Body.Children.Add(Text("Sign in to Google Drive in your browser. Download the backup to this PC, then choose it here to restore.", 14, Ink, 10));
        var actions = Actions(form.Body);
        actions.Children.Add(Button("Choose downloaded backup", () =>
        {
            form.Window.Close();
            ChooseRestoreBackup(fromBrowser: true);
        }, true, form.Window));
        actions.Children.Add(Button("Open Google Drive", () => RunAsync(OpenDriveAsync, form.Window), owner: form.Window));
        actions.Children.Add(new Button { Content = T("Cancel"), IsCancel = true, MinHeight = 36 });
        form.Window.Loaded += (_, _) => RunAsync(OpenDriveAsync, form.Window);
        form.Window.ShowDialog();
    }

    private async Task ConnectGoogleAsync()
    {
        RequireCloudConfigured();
        Store.EnsureBusinessId();
        using var cancel = new CancellationTokenSource();
        ConnectResult result;
        using (ShowWaiting("Waiting for Google sign-in…",
            "A browser window has opened. Sign in with the Google account you want to use for backups, then return here. Your Google password is never typed into this app.",
            cancel, this, disableOwner: true))
            result = await Cloud.ConnectAsync(OpenBrowser, cancel.Token);
        Store.RecordActivity("Google Drive connected", result.Email);
        if (result.NewRecoveryKey is not null) ShowRecoveryKey(result.NewRecoveryKey, mandatory: true);
        RenderWorkspace();
        await SyncNowAsync();
    }

    private async Task DisconnectGoogleAsync()
    {
        var answer = MessageBox.Show(this, T("Disconnect Google Drive? Online backups will stop. Backups already in Google Drive are kept."),
            T("Disconnect Google Drive"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        await Cloud.DisconnectAsync(default);
        Store.RecordActivity("Google Drive disconnected", "");
        RenderWorkspace();
    }

    private Task SyncGoogleAsync()
    {
        var status = Cloud.Status();
        return status.Connected && !status.ReconnectNeeded ? SyncNowAsync() : ConnectGoogleAsync();
    }

    private async Task SyncNowAsync()
    {
        var outcome = await Cloud.BackupNowAsync(BackupKind.Manual);
        UpdateSyncAvailability();
        if (outcome.Code == "Busy") throw new BackupBusyException();
        if (outcome.Code is "NotConnected" or "NotConfigured") throw new InvalidOperationException("Connect Google Drive first.");
    }

    private void BackupSettings()
    {
        var form = Form("Backup settings");
        var daily = new CheckBox { Content = T("Back up automatically every day"), IsChecked = Cloud.Enabled, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(daily, T("Back up automatically every day"));
        form.Body.Children.Add(daily);
        var autoSync = new CheckBox { Content = T("Automatically sync changes when online"), IsChecked = Cloud.AutoSyncEnabled,
            IsEnabled = Cloud.Configured, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(autoSync, T("Automatically sync changes when online"));
        form.Body.Children.Add(autoSync);
        var time = Field(form.Body, "Backup time (India time, HH:MM)", new TextBox { Text = Cloud.ScheduleTime, MaxLength = 5 });
        form.Body.Children.Add(Text("The program must be open at that time. If the PC was off, the backup runs when the program is opened next.", 13, Muted, 10));
        form.Body.Children.Add(Text("Backups are kept until you delete them yourself in File Explorer or Google Drive.", 13, Muted, 10));
        Submit(form, "Save settings", () =>
        {
            Cloud.Configure(daily.IsChecked == true, time.Text,
                autoSync.IsEnabled ? autoSync.IsChecked == true : null);
            Store.RecordActivity("Backup settings changed", "");
        });
    }

    private void ShowRecoveryKeyAfterPassword()
    {
        if (Cloud.RecoveryKeyText() is null) throw new InvalidOperationException("The recovery key is missing. Create a new recovery key in Backup & Restore.");
        var form = Form("Show recovery key");
        form.Body.Children.Add(Text("Enter your password to see the recovery key.", 14, Muted, 6));
        var password = Field(form.Body, "Current password", new PasswordBox());
        if (!Submit(form, "Show recovery key", () => Store.ConfirmPassword(password.Password), refresh: false)) return;
        Cloud.NoteRecoveryKeyShown();
        Store.RecordActivity("Recovery key shown", "");
        ShowRecoveryKey(Cloud.RecoveryKeyText()!, mandatory: false);
    }

    private void CreateRecoveryKey()
    {
        var answer = MessageBox.Show(this, T("Make a new recovery key? Backups made with an older key can only be opened with that older key."),
            T("Create recovery key"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        ShowRecoveryKey(Cloud.CreateRecoveryKey(), mandatory: true);
        Store.RecordActivity("Recovery key created", "");
        RenderWorkspace();
    }

    private void ShowRecoveryKey(string key, bool mandatory)
    {
        var form = Form("Your recovery key", 600);
        form.Body.Children.Add(Text("Keep this key in a safe place, for example printed and locked away. Without it your online backups cannot be opened on another PC or after Windows is reinstalled. The key is never sent to Google.", 14, Ink, 8));
        var box = new TextBox { Text = key, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 19, TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(box, T("Recovery key"));
        form.Body.Children.Add(box);
        CheckBox? saved = null;
        if (mandatory)
        {
            saved = new CheckBox { Content = T("I have saved my recovery key in a safe place"), Margin = new Thickness(0, 14, 0, 0) };
            AutomationProperties.SetName(saved, T("I have saved my recovery key in a safe place"));
            form.Body.Children.Add(saved);
        }
        var actions = Actions(form.Body);
        actions.Children.Add(Button("Copy key", () => Clipboard.SetText(key), owner: form.Window));
        actions.Children.Add(Button("Save key to file", () =>
        {
            var dialog = new SaveFileDialog { Filter = T("Text file (*.txt)|*.txt"), FileName = "daily-emi-recovery-key.txt" };
            if (dialog.ShowDialog(form.Window) == true) File.WriteAllText(dialog.FileName, key + Environment.NewLine);
        }, owner: form.Window));
        var done = Button("Done", form.Window.Close, true, form.Window);
        done.IsEnabled = saved is null;
        if (saved is not null)
        {
            saved.Checked += (_, _) => done.IsEnabled = true;
            saved.Unchecked += (_, _) => done.IsEnabled = false;
        }
        actions.Children.Add(done);
        form.Window.ShowDialog();
    }

    // ---- Restore and download ----------------------------------------------------------------------------------

    private async Task RestoreFromDriveAsync(bool download)
    {
        bool signedIn = Store.CurrentUser is not null;
        if (signedIn) Store.RequireAdmin();
        if (!Cloud.Configured)
        {
            RestoreThroughBrowser();
            return;
        }
        var form = Form(download ? "Download from Google Drive" : "Restore from Google Drive", 720);
        DriveSession? session = Cloud.ConnectedSession();
        List<DriveFile> files = [];
        var account = RawText("", 14, Muted, 4);
        form.Body.Children.Add(Text(download
            ? "Choose a backup to save as an encrypted file. You need your recovery key to open it later."
            : "Sign in to the Google account that holds your backups, choose one, and enter your recovery key.", 14, Ink, 6));
        form.Body.Children.Add(account);
        var list = new ContentControl { Margin = new Thickness(0, 10, 0, 0) };
        DataGrid? grid = null;
        form.Body.Children.Add(list);
        var go = Button(download ? "Download backup" : "Restore and Sign In", () => { }, true, form.Window);
        TextBox? key = null, name = null;
        PasswordBox? password = null;

        async Task LoadAsync()
        {
            account.Text = session is null ? "" : $"{T("Google account")}: {session.Token.Email}";
            files = await Cloud.ListAsync(session!, default);
            if (files.Count == 0)
            {
                list.Content = Text("No backups were found in this Google account.", 14, Muted, 4);
                go.IsEnabled = false;
                return;
            }
            var rows = files.Select((file, index) => new object?[]
            {
                (index + 1).ToString(CultureInfo.InvariantCulture), LocalTime(file.Created == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : BackupTime(file)),
                file.Property("bname").Length > 0 ? file.Property("bname") : "—", FormatSize(file.Size), file.Name
            }).ToList();
            var table = Table(rows, ["ID", "Backup date and time", "Business", "Size", "File"], [], 240);
            grid = table.Grid;
            list.Content = table.View;
            go.IsEnabled = true;
        }

        async Task SignInAsync()
        {
            using var cancel = new CancellationTokenSource();
            using (ShowWaiting("Waiting for Google sign-in…", "A browser window has opened. Sign in with the Google account that holds your backups, then return here.",
                cancel, form.Window, disableOwner: false))
                session = await Cloud.SignInAsync(OpenBrowser, cancel.Token);
            await LoadAsync();
        }

        var signInActions = Actions(form.Body);
        signInActions.Children.Add(Button(session is null ? "Sign in with Google" : "Use a different Google account", () => RunAsync(SignInAsync, form.Window), session is null, form.Window));
        if (!download)
        {
            key = Field(form.Body, "Recovery key (needed on a new PC)", new TextBox { MaxLength = 80, FontFamily = new FontFamily("Consolas") });
            if (!signedIn)
            {
                name = Field(form.Body, "Administrator username from the backup", new TextBox());
                password = Field(form.Body, "Administrator password from the backup", new PasswordBox());
            }
        }
        go.IsEnabled = false;
        go.Click += (_, _) => RunAsync(async () =>
        {
            var file = files[(int)SelectedId(grid!) - 1];
            if (download)
            {
                var save = new SaveFileDialog { Filter = T("Encrypted backup (*.demibak)|*.demibak"), FileName = file.Name, OverwritePrompt = false };
                if (save.ShowDialog(form.Window) != true) return;
                if (File.Exists(save.FileName)) throw new InvalidOperationException("A file already uses this name. Choose a new name for your backup.");
                await Cloud.DownloadAsync(session!, file, save.FileName, default);
                MessageBox.Show(form.Window, T("The encrypted backup was saved. Keep your recovery key safe; you need it to restore this file."),
                    T("Download from Google Drive"), MessageBoxButton.OK, MessageBoxImage.Information);
                form.Window.DialogResult = true;
                return;
            }
            go.IsEnabled = false;
            try
            {
                using var prepared = await Cloud.PrepareRestoreAsync(session, file, null, key!.Text, default);
                Store.Restore(prepared.DatabasePath, name is null ? null : new Credentials(name.Text, password!.Password));
                Cloud.CompleteRestore(prepared, session!.Token, "Google Drive");
            }
            finally { go.IsEnabled = true; }
            form.Window.DialogResult = true;
        }, form.Window);
        var actions = Actions(form.Body);
        actions.Children.Add(go);
        actions.Children.Add(new Button { Content = T("Cancel"), IsCancel = true, MinHeight = 36, Padding = new Thickness(13, 7, 13, 7) });
        if (session is not null) form.Window.Loaded += (_, _) => RunAsync(LoadAsync, form.Window);
        if (form.Window.ShowDialog() != true || download) return;
        signInLanguage = null;
        ApplyPreferences(Store.SignInPreferences);
        ShowLogin();
    }

    private static DateTimeOffset BackupTime(DriveFile file) =>
        DateTimeOffset.TryParseExact(file.Property("at"), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : file.Created;

    private sealed class Waiting(Window window, UIElement? owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner is not null) owner.IsEnabled = true;
            window.Close();
        }
    }

    /// <summary>A small window shown while the browser sign-in or a download is running. Closing it cancels the operation.</summary>
    private Waiting ShowWaiting(string title, string message, CancellationTokenSource cancel, Window owner, bool disableOwner)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(Text(title, 20, Ink, 0, true));
        panel.Children.Add(Text(message, 14, Muted, 10));
        var window = new Window { Owner = owner, Title = T(title), Width = 460, SizeToContent = SizeToContent.Height, FontFamily = FontFamily, FontSize = FontSize,
            Background = palette.Background, Foreground = Ink, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, Content = panel };
        var actions = Actions(panel);
        actions.Children.Add(new Button { Content = T("Cancel"), MinHeight = 36, Padding = new Thickness(13, 7, 13, 7) });
        ((Button)actions.Children[0]).Click += (_, _) => cancel.Cancel();
        window.Closed += (_, _) => { try { cancel.Cancel(); } catch (ObjectDisposedException) { } };
        UIElement? disabled = disableOwner ? Root : null;
        if (disabled is not null) disabled.IsEnabled = false;
        window.Show();
        return new Waiting(window, disabled);
    }
}
