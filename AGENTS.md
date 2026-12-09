# Keep the user guide current

- Review `doc/User-Guide.html` whenever changing the application, data schema, or Windows installer.
- In the same change, update every affected workflow, screen or button name, example, permission, and data-handling instruction. Internal changes still need a review for their effect on users.
- When changing the app version, update the guide’s `application-version` value and verify that the guide covers the release.
- Use the guide in `doc/User-Guide.html` as the source for user instructions. Setup installs this file and adds a Start menu shortcut.
- `doc/User-Guide.gu.html` is the Gujarati translation of the guide, with Gujarati screenshots in `doc/images/gu`. Keep it in step with the English guide in the same change: same sections, workflows and version. Use the exact Gujarati screen and button names from `src/DailyEMICollectionManager/UiText.cs`.
- `doc/User-Guide.pdf` and `doc/User-Guide.gu.pdf` are made from the HTML guides and must always match them. After any change to a guide or its screenshots, run `doc/Build-UserGuidePdf.ps1` (needs Microsoft Edge or Chrome) and include the new PDFs in the same change. `build.ps1` also regenerates them before building Setup.exe, and Setup installs both with their own Start menu shortcuts.
