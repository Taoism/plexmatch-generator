# PlexMatch Generator

A Windows WPF desktop app targeting .NET 10. It connects to Plex, loads movie or TV libraries, previews Plex match hints, and writes `.plexmatch` files beside the selected media folders.

The application icon is in `Assets/plexmatch-generator.ico` (Windows multi-size icon) with its source artwork in `Assets/plexmatch-generator.png`.

## Screenshots

The screenshots use fictional sample library entries and do not show a connected Plex server.

| Light mode | Dark mode |
| --- | --- |
| ![PlexMatch Generator in light mode](docs/screenshots/light-mode.png) | ![PlexMatch Generator in dark mode](docs/screenshots/dark-mode.png) |

## Run

Open `PlexMatchGenerator.sln` in Visual Studio 2026, or run:

```powershell
dotnet run --project .\PlexMatchGenerator.csproj
```

## Connect

Enter the Plex Media Server base URL (for example `http://192.168.1.20:32400`) and choose **Sign in with Plex**. The app opens Plex's authorization page in your browser and retrieves the token after you approve the sign-in. Manual token entry remains available under **Enter token manually**. Plex client identity headers can be customized under **Plex client identity**. The client identifier is generated once and reused. The token is protected for the current Windows user with DPAPI when **Remember token securely on this PC** is enabled. Then choose **Connect and load libraries**.

Choose **Options → Appearance → Light** or **Dark**; the selected theme is saved with the app settings.

Choose a movie, TV, or music library and load its items. The optional path mapping uses `Plex root : local root`, for example `/media/tv : Z:\TV`. Review the target folder and `.plexmatch` preview, then generate selected files. Existing files are skipped by default. If a Plex path is unavailable, the app tries equivalent mounted-drive paths and searches for a unique matching folder only when generating; it does not create missing media directories. For TV libraries, **Create per-season files** creates season hints in the folders containing that season's episodes. Music libraries list FLAC and MP3 tracks and show the NFO reference URL for each track.

Use **Match to item** to make an item reuse another loaded item's Plex title, year, IDs, and GUID. Extras detected from an `Extras` folder are categorized from their filenames (for example, trailers and featurettes) and linked automatically when the parent title is found. The app writes only the `.plexmatch` file; it does not rename or move media folders. Plex still uses its folder and filename conventions to classify extras.

Select an item to view or edit its IMDb, TMDB, and TVDB IDs. IDs exposed by Plex are filled in automatically. **Find** opens the matching provider's title search in your browser when you need to look up or verify an ID. The ID values are included in the generated hint preview and file.

When loading items, the app also checks the Plex-visible local media directory for a matching `.nfo` file (`movie.nfo`, `tvshow.nfo`, a media/show name match, or the only NFO in that folder). Standard `<uniqueid>` tags, provider ID tags, and IMDb/TMDB/TVDB URLs are read. NFO IDs override Plex IDs when present. The item list marks directories where an NFO was found. An NFO containing a direct ThePosterDB asset URL will prefill the poster URL field.

ThePosterDB has no public poster-search API, so **Find on ThePosterDB** opens its title search in a browser. Copy a poster's direct asset URL (`https://theposterdb.com/api/assets/<id>`) into the app and choose **Apply poster**. Plex fetches the image and applies it to the selected item; the Plex server must be able to reach ThePosterDB.

Music track NFO URLs are displayed as source links and open in the browser. Plex documents `.plexmatch` matching hints for TV series; the app therefore disables `.plexmatch` generation for music libraries.

Generated hints include the Plex title, year when available, and provider GUID when Plex returns one. Files are UTF-8 without a byte order mark.

## Notes

- The app writes `.plexmatch` files directly to existing mapped target folders, so the machine running it needs filesystem access to those paths.
- TV per-season processing queries Plex for each show's seasons and episode paths. Large libraries may take longer with this option enabled.
- Connection settings are stored under `%APPDATA%\PlexMatchGenerator`; the token is DPAPI-encrypted when remembered.
