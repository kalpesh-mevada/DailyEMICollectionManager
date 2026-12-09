# Daily EMI Collection Manager

An offline Windows app for daily instalment collections. The x64 installer includes the .NET desktop runtime. It runs on Windows 10 build 19041 or later and Windows 11.

## User guide

For installation, daily workflows, administration, and recovery, open the [offline user guide](doc/User-Guide.html). After installation, it is also available from the **Daily EMI Collection Manager → User Guide** shortcut in Start.

## Build and verify

Use the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and [Inno Setup 6](https://jrsoftware.org/inno-setup/downloads).

```powershell
.\build.ps1 -Iscc 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
dotnet run --project tests/RetentionChecks -c Release
dotnet run --project tests/WindowsJourneyChecks -c Release
dotnet run --project tests/CloudBackupChecks -c Release
```

The build writes `artifacts\Setup.exe`. To sign the application, installer, and uninstaller, pass `-CertificateThumbprint` with the publisher certificate’s thumbprint and supply `-SignTool` if the Windows SDK SignTool is outside PATH. Add `-MachineCertificateStore` for a machine-store certificate. The script timestamps and verifies the signatures. [Microsoft SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool) · [Inno Setup signing](https://jrsoftware.org/inno-setup/documentation/topic_setup_signtool.htm)

Run `tests/CloudBackupChecks` for the encrypted backup and Drive workflows. To ship direct uploads with **Sync Now**, automatic Drive backup, and in-app restore, build with `-GoogleDesktopClient 'path\to\desktop-client.json'` using the publisher's registered Google Desktop app client. Setup includes the client configuration. Customers approve access in their browser on first use. Direct uploads go to **Daily EMI Collector Manager Backup** in My Drive. Builds without a publisher client offer manual browser uploads. Keep the client file out of version control.

The WPF checks use synthetic records. The retention checks cover the Ramesh example, Excel output, SQLite backups, restoration, and migration. Run `tests\Verify-Installer.ps1` from an elevated PowerShell session for fresh install, uninstall, reinstall, and upgrade checks. The script uses a separate product ID and data folder.

Review the user guide in the same change as the application or installer. The build checks that the guide version matches the application version before creating Setup. See the [documentation maintenance instructions](AGENTS.md).
