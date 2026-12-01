using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using System.Xml.Linq;

namespace PlexMatchGenerator;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<MediaItem> _items = [];
    private ICollectionView _itemsView = null!;
    private readonly Dictionary<string, List<PosterSearchResult>> _posterDbResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<PosterSearchResult> _posterDbPosterChoices = [];
    private bool _posterDbPaneVisible;
    private bool _posterDbPaneAutoOpen = true;
    private bool _posterDbPageVisible;
    private bool _loadingPosterDbResults;
    private bool _posterDbBrowserReady;
    private bool _posterDbBrowserInitializing;
    private Uri? _pendingPosterDbUri;
    private string? _posterDbScrollbarScriptId;
    private double _posterDbPaneWidth = 560;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly JsonSerializerOptions SettingsJsonOptions = new() { WriteIndented = true };
    private string _token = "";
    private bool _loadingSettings;
    private bool _loadingProviderIds;
    private bool _loadingNfoLinks;
    private bool _loadingRelatedMatch;
    private bool _settingLibraryRootMappings;
    private bool _rootMappingsManuallyEdited;
    private string _localPosterPath = "";
    private CancellationTokenSource? _loadCancellation;
    private const int PlexPageSize = 200;
    private string _selectedTheme = "System";
    private string[] _searchTerms = [];
    private readonly Dictionary<string, string> _resolvedPathCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<string>>? _directoryNameIndex;

    public MainWindow()
    {
        InitializeComponent();
        _itemsView = CollectionViewSource.GetDefaultView(_items);
        _itemsView.Filter = MatchesLibrarySearch;
        ItemsGrid.ItemsSource = _itemsView;
        PosterDbPostersBox.ItemsSource = _posterDbPosterChoices;
        LoadSettings();
        if (string.IsNullOrWhiteSpace(ClientIdBox.Text)) ClientIdBox.Text = Guid.NewGuid().ToString("N");
        UpdateThemeMenuChecks();
        ApplySelectedTheme();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        Closed += (_, _) =>
        {
            SaveSettings();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeTitleBarTheme();
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Creating a Plex sign-in request…");
            if (string.IsNullOrWhiteSpace(ClientIdBox.Text)) ClientIdBox.Text = Guid.NewGuid().ToString("N");
            SaveSettings();
            using var createRequest = new HttpRequestMessage(HttpMethod.Post, "https://plex.tv/api/v2/pins?strong=true");
            AddPlexIdentityHeaders(createRequest);
            createRequest.Headers.Accept.ParseAdd("application/json");
            using var createResponse = await _http.SendAsync(createRequest, CancellationToken.None);
            createResponse.EnsureSuccessStatusCode();
            using var pinDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(CancellationToken.None));
            var pin = pinDocument.RootElement;
            var pinId = pin.GetProperty("id").ToString();
            var code = pin.GetProperty("code").GetString();
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("Plex did not return a sign-in code.");

            var product = Uri.EscapeDataString(ProductBox.Text.Trim());
            var authUrl = $"https://app.plex.tv/auth#?clientID={Uri.EscapeDataString(ClientIdBox.Text.Trim())}&code={Uri.EscapeDataString(code)}&context%5Bdevice%5D%5Bproduct%5D={product}";
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
            StatusText.Text = "Complete sign-in in your browser. Waiting for Plex authorization…";

            for (var attempt = 0; attempt < 240; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
                using var pollRequest = new HttpRequestMessage(HttpMethod.Get, $"https://plex.tv/api/v2/pins/{Uri.EscapeDataString(pinId)}");
                AddPlexIdentityHeaders(pollRequest);
                pollRequest.Headers.Accept.ParseAdd("application/json");
                using var pollResponse = await _http.SendAsync(pollRequest, CancellationToken.None);
                pollResponse.EnsureSuccessStatusCode();
                using var pollDocument = JsonDocument.Parse(await pollResponse.Content.ReadAsStringAsync(CancellationToken.None));
                if (pollDocument.RootElement.TryGetProperty("authToken", out var authToken) && authToken.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(authToken.GetString()))
                {
                    _token = authToken.GetString()!;
                    TokenBox.Password = _token;
                    SaveSettings();
                    StatusText.Text = "Signed in to Plex. Your token is ready; connect to your server.";
                    return;
                }
            }
            throw new TimeoutException("Plex sign-in timed out. Choose Sign in with Plex to try again.");
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Connecting to Plex…");
            _token = TokenBox.Password.Trim();
            if (string.IsNullOrWhiteSpace(_token)) throw new InvalidOperationException("Sign in with Plex or enter an X-Plex-Token first.");
            if (string.IsNullOrWhiteSpace(ClientIdBox.Text)) ClientIdBox.Text = Guid.NewGuid().ToString("N");
            if (!Uri.TryCreate(ServerUrlBox.Text.Trim().TrimEnd('/'), UriKind.Absolute, out var serverUri) ||
                (serverUri.Scheme != Uri.UriSchemeHttp && serverUri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("Enter a valid Plex server URL, including http:// or https://.");
            SaveSettings();
            var xml = await GetXmlAsync(new Uri(serverUri, "library/sections"), cancellationToken: CancellationToken.None);
            var libraries = xml.Root?.Elements("Directory")
                .Where(node => node.Attribute("type")?.Value is "movie" or "show" or "artist")
                .Select(node => new LibrarySection(
                    node.Attribute("key")?.Value ?? "",
                    node.Attribute("title")?.Value ?? "",
                    node.Attribute("type")?.Value ?? "",
                    node.Elements("Location").Select(location => location.Attribute("path")?.Value ?? "")
                        .Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
                .Where(section => section.Key.Length > 0).ToList() ?? [];
            SetLibraryRootMappings(libraries);
            LibraryBox.ItemsSource = libraries;
            LibraryBox.SelectedIndex = libraries.Count > 0 ? 0 : -1;
            ShowSelectedLibraryFolders();
            PreviewButton.IsEnabled = libraries.Count > 0;
            StatusText.Text = $"Connected. Found {libraries.Count} libraries.";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryBox.SelectedItem is not LibrarySection section) return;
        try
        {
            _loadCancellation = new CancellationTokenSource();
            LoadProgress.Visibility = Visibility.Visible;
            LoadProgress.IsIndeterminate = true;
            LoadProgress.Value = 0;
            CancelLoadButton.Visibility = Visibility.Visible;
            CancelLoadButton.IsEnabled = true;
            SetBusy(true, "Loading library items…");
            LibrarySearchBox.Clear();
            _searchTerms = [];
            _items.Clear();
            if (section.Type == "artist")
            {
                await LoadMusicItemsAsync(section, _loadCancellation.Token);
                return;
            }
            PreviewHeading.Text = ".plexmatch preview";
            GenerateButton.Content = "Generate selected files";
            GenerateButton.IsEnabled = true;
            var url = BuildServerUri($"library/sections/{Uri.EscapeDataString(section.Key)}/all?includeGuids=1");
            var nodes = await GetPagedElementsAsync(_ => url, element => element.Name.LocalName is "Video" or "Directory", _loadCancellation.Token);
            foreach (var node in nodes)
            {
                _loadCancellation.Token.ThrowIfCancellationRequested();
                var target = GetTargetPath(node, section.Type);
                if (string.IsNullOrWhiteSpace(target)) continue;
                var localTargetPath = RemapPath(target);
                var mediaFile = GetMediaFile(node) ?? "";
                var extra = GetExtraInfo(localTargetPath, mediaFile, node.Attribute("title")?.Value ?? "", node, nodes);
                var item = new MediaItem
                {
                    RatingKey = node.Attribute("ratingKey")?.Value ?? "",
                    Title = node.Attribute("title")?.Value ?? "(untitled)",
                    Year = node.Attribute("year")?.Value ?? "",
                    Type = extra is null ? section.Type == "show" ? "TV show" : "Movie" : extra.Type,
                    TargetPath = localTargetPath,
                    Guid = GetGuid(node),
                    ImdbId = GetProviderId(node, "imdb"),
                    TmdbId = GetProviderId(node, "tmdb"),
                    TvdbId = GetProviderId(node, "tvdb"),
                    PlexImdbId = GetProviderId(node, "imdb"),
                    PlexTmdbId = GetProviderId(node, "tmdb"),
                    PlexTvdbId = GetProviderId(node, "tvdb"),
                    EditionTitle = node.Attribute("editionTitle")?.Value ?? "",
                    Selected = true,
                    IsShow = section.Type == "show",
                    IsExtra = extra is not null,
                    ExtraParentTitle = extra?.ParentTitle ?? "",
                    ExtraType = extra?.Type ?? "",
                    MediaFile = mediaFile
                };
                item.NfoCandidates = NfoMetadataReader.FindCandidates(item.TargetPath, item.MediaFile, item.IsShow, GetNfoRules(item.IsShow));
                ApplyNfo(item, NfoMetadataReader.Read(item.TargetPath, item.MediaFile, item.IsShow, customRules: GetNfoRules(item.IsShow)));
                if (SkipExistingMatchesCheck.IsChecked == true && item.ShouldSkipExistingMatch) item.Selected = false;
                item.Content = MakeContent(item);
                item.Status = File.Exists(Path.Combine(item.TargetPath, ".plexmatch")) ? "Exists" : "New";
                _items.Add(item);
                if (section.Type == "show" && SeasonProcessingCheck.IsChecked == true)
                    await AddSeasonItemsAsync(item, node, _loadCancellation.Token);
            }
            LinkDetectedExtrasToLoadedItems();
            foreach (var item in _items) item.Content = MakeContent(item);
            CountLabel.Text = $"{_items.Count} item(s)";
            if (_items.Count > 0) ItemsGrid.SelectedIndex = 0;
            StatusText.Text = $"Loaded {_items.Count} items from {section.Title}. Select an item to review its file.";
        }
        catch (OperationCanceledException) { StatusText.Text = $"Loading cancelled. Kept {_items.Count} items already loaded."; }
        catch (Exception ex) { ShowErrorWithDetails(ex); }
        finally
        {
            _loadCancellation?.Dispose(); _loadCancellation = null;
            CancelLoadButton.IsEnabled = false; CancelLoadButton.Visibility = Visibility.Collapsed; LoadProgress.Visibility = Visibility.Collapsed; LoadProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async Task LoadMusicItemsAsync(LibrarySection section, CancellationToken cancellationToken)
    {
        var url = BuildServerUri($"library/sections/{Uri.EscapeDataString(section.Key)}/all?type=10&includeGuids=1");
        var tracks = await GetPagedElementsAsync(_ => url, element => element.Name.LocalName == "Track", cancellationToken);
        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = track.Elements("Media").Elements("Part")
                .Select(part => part.Attribute("file")?.Value)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && IsSupportedMusicFile(path));
            if (string.IsNullOrWhiteSpace(file)) continue;
            var directory = Path.GetDirectoryName(file);
            if (string.IsNullOrWhiteSpace(directory)) continue;

            var target = RemapPath(directory);
            var nfo = NfoMetadataReader.Read(target, file, false, customRules: MovieNfoRulesBox.Text);
            var extension = Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
            var item = new MediaItem
            {
                RatingKey = track.Attribute("ratingKey")?.Value ?? "",
                PosterRatingKey = track.Attribute("parentRatingKey")?.Value ?? "",
                Title = track.Attribute("title")?.Value ?? Path.GetFileNameWithoutExtension(file),
                Year = track.Attribute("parentYear")?.Value ?? "",
                Type = $"{extension} track",
                PlexMatchStatus = "N/A (music)",
                TargetPath = target,
                Guid = track.Attribute("guid")?.Value ?? "",
                Artist = track.Attribute("grandparentTitle")?.Value ?? "",
                AlbumArtist = track.Attribute("grandparentTitle")?.Value ?? "",
                Album = track.Attribute("parentTitle")?.Value ?? "",
                TrackNumber = track.Attribute("index")?.Value ?? "",
                NfoPath = nfo.FilePath,
                StoreUrl = nfo.StoreUrl,
                StoreLinks = nfo.Links,
                PosterAssetUrl = nfo.PosterAssetUrl,
                ImdbId = nfo.ImdbId,
                TmdbId = nfo.TmdbId,
                TvdbId = nfo.TvdbId,
                Selected = true
            };
            item.MediaFile = file;
            item.NfoCandidates = NfoMetadataReader.FindCandidates(target, file, false, MovieNfoRulesBox.Text);
            var tags = AudioTagReader.Read(file);
            item.Content = MakeMusicDetails(item, file, tags);
            item.Status = GetMusicDiagnostics(item, tags);
            _items.Add(item);
        }

        CountLabel.Text = $"{_items.Count} FLAC/MP3 track(s)";
        if (_items.Count > 0) ItemsGrid.SelectedIndex = 0;
        PreviewHeading.Text = "Music track details";
        PreviewText.Text = _items.FirstOrDefault()?.Content ?? "No FLAC or MP3 tracks were found in this Plex music library.";
        GenerateButton.Content = "Plex music libraries do not use .plexmatch hints";
        GenerateButton.IsEnabled = false;
        StatusText.Text = $"Loaded {_items.Count} FLAC/MP3 tracks from {section.Title}; embedded-tag diagnostics and NFO links are shown per track.";
    }

    private static bool IsSupportedMusicFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".flac", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase);
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryBox.SelectedItem is LibrarySection { Type: "artist" }) return;
        ItemsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ItemsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var selected = _items.Where(item => item.Selected).ToList();
        if (selected.Count == 0) { StatusText.Text = "Select one or more rows to generate."; return; }
        foreach (var item in selected)
            item.TargetPath = ResolveLocalDirectory(item.TargetPath);
        var behavior = (OverwriteBehaviorBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Skip";
        var plan = selected.Select(item =>
        {
            var path = Path.Combine(item.TargetPath, ".plexmatch");
            var action = !File.Exists(path) ? "Create" : behavior switch
            {
                "Skip" => "Skip existing",
                "Back up and replace" => "Back up, then replace",
                _ => "Replace existing"
            };
            return new GenerationPlanEntry(item, path, action);
        }).ToList();
        if (!ReviewGenerationPlan(plan)) { StatusText.Text = "Generation cancelled; no files were changed."; return; }
        var written = 0;
        var skipped = 0;
        var errors = new List<string>();
        var log = new List<string> { $"Generation run: {DateTimeOffset.Now:O}", $"Library: {(LibraryBox.SelectedItem as LibrarySection)?.Title}", $"Existing-file behavior: {behavior}" };
        foreach (var entry in plan)
        {
            var item = entry.Item;
            try
            {
                if (!Directory.Exists(item.TargetPath))
                    throw new DirectoryNotFoundException($"Target folder is not available in Windows: {item.TargetPath}. Check the library path mapping or connect the drive.");
                var path = entry.Path;
                if (File.Exists(path))
                {
                    if (behavior == "Skip") { skipped++; item.Status = "Skipped"; log.Add($"SKIP | {path}"); continue; }
                    if (behavior == "Back up and replace")
                    {
                        var backup = CreateBackupPath(path);
                        File.Copy(path, backup, false);
                        log.Add($"BACKUP | {path} -> {backup}");
                    }
                }
                File.WriteAllText(path, item.Content, new UTF8Encoding(false));
                written++;
                item.Status = "Generated";
                log.Add($"WRITE | {path}");
            }
            catch (Exception ex) { errors.Add($"{item.Title}: {ex.Message}"); item.Status = "Error"; log.Add($"ERROR | {entry.Path} | {ex.Message}"); }
        }
        var logDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlexMatchGenerator", "Logs");
        Directory.CreateDirectory(logDirectory);
        var logPath = Path.Combine(logDirectory, $"generation-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        File.WriteAllLines(logPath, log, new UTF8Encoding(false));
        PreviewHeading.Text = "Generation log";
        PreviewText.Text = string.Join(Environment.NewLine, log);
        StatusText.Text = $"Generated {written}; skipped {skipped}; errors {errors.Count}. Log: {logPath}";
        if (errors.Count > 0) MessageBox.Show(string.Join(Environment.NewLine, errors.Take(12)), "Some files could not be written", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private bool ReviewGenerationPlan(List<GenerationPlanEntry> plan)
    {
        var dialog = new Window
        {
            Title = "Review .plexmatch changes", Owner = this, Width = 780, Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"), ResizeMode = ResizeMode.CanResize
        };
        var panel = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var confirm = new Button { Content = "Write these files", Padding = new Thickness(14, 7, 14, 7), IsDefault = true };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel); actions.Children.Add(confirm); DockPanel.SetDock(actions, Dock.Bottom); panel.Children.Add(actions);
        var list = new ListBox { ItemsSource = plan, DisplayMemberPath = nameof(GenerationPlanEntry.Description) };
        DockPanel.SetDock(list, Dock.Bottom); panel.Children.Add(list);
        var heading = new TextBlock { Text = $"{plan.Count} planned file operation(s). Review paths and actions before writing.", Margin = new Thickness(0, 0, 0, 10), FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading);
        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }

    private static string CreateBackupPath(string path)
    {
        var backup = path + ".bak";
        for (var suffix = 1; File.Exists(backup); suffix++) backup = path + $".bak-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}";
        return backup;
    }

    private async Task<XDocument> GetXmlAsync(Uri uri, int? containerStart = null, int? containerSize = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", _token);
        AddPlexIdentityHeaders(request);
        if (containerStart.HasValue) request.Headers.TryAddWithoutValidation("X-Plex-Container-Start", containerStart.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (containerSize.HasValue) request.Headers.TryAddWithoutValidation("X-Plex-Container-Size", containerSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"Plex returned {(int)response.StatusCode} {response.ReasonPhrase}. {body}");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken);
    }

    private async Task<List<XElement>> GetPagedElementsAsync(Func<int, Uri> uriFactory, Func<XElement, bool> predicate, CancellationToken cancellationToken)
    {
        var result = new List<XElement>();
        var start = 0;
        var total = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var xml = await GetXmlAsync(uriFactory(start), start, PlexPageSize, cancellationToken);
            if (int.TryParse(xml.Root?.Attribute("totalSize")?.Value, out var parsedTotal)) total = parsedTotal;
            var page = xml.Root?.Elements().Where(predicate).ToList() ?? [];
            result.AddRange(page);
            if (total > 0)
            {
                LoadProgress.IsIndeterminate = false; LoadProgress.Maximum = total; LoadProgress.Value = Math.Min(result.Count, total);
            }
            if (page.Count < PlexPageSize || (total >= 0 && result.Count >= total)) break;
            start += page.Count;
        }
        return result;
    }

    private void AddPlexIdentityHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("X-Plex-Product", ProductBox.Text.Trim());
        request.Headers.TryAddWithoutValidation("X-Plex-Device", DeviceBox.Text.Trim());
        request.Headers.TryAddWithoutValidation("X-Plex-Platform", PlatformBox.Text.Trim());
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", ClientIdBox.Text.Trim());
    }

    private Uri BuildServerUri(string relative)
    {
        var baseUri = new Uri(ServerUrlBox.Text.Trim().TrimEnd('/') + "/");
        return new Uri(baseUri, relative);
    }

    private static string? GetTargetPath(XElement node, string type)
    {
        var location = node.Element("Location")?.Attribute("path")?.Value;
        if (!string.IsNullOrWhiteSpace(location) && type == "show") return location;
        var file = node.Element("Media")?.Element("Part")?.Attribute("file")?.Value;
        return string.IsNullOrWhiteSpace(file) ? null : Path.GetDirectoryName(file);
    }

    private static PlexExtraInfo? GetExtraInfo(string targetPath, string mediaFile, string itemTitle, XElement currentNode, IReadOnlyCollection<XElement> libraryNodes)
    {
        var folders = targetPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string? folderTitle = null;
        for (var index = 0; index < folders.Length; index++)
        {
            var match = ExtraFolderTokenRegex().Match(folders[index]);
            if (!match.Success) continue;
            var prefix = folders[index][..match.Index].Trim(' ', '.', '_', '-');
            folderTitle = prefix.Length > 0 ? prefix : index > 0 ? folders[index - 1] : null;
            break;
        }
        if (folderTitle is null) return null;

        var cleanedFolderTitle = CleanExtraParentTitle(folderTitle);
        var prefixTokens = GetNameTokens(cleanedFolderTitle);
        var parentTitle = libraryNodes
            .Where(node => !ReferenceEquals(node, currentNode) && node.Name.LocalName == "Video")
            .Select(node => node.Attribute("title")?.Value ?? "")
            .Select(title => new { Title = title, Tokens = GetNameTokens(title) })
            .Where(candidate => candidate.Tokens.Length > 0 && candidate.Tokens.Length <= prefixTokens.Length &&
                candidate.Tokens.SequenceEqual(prefixTokens.Take(candidate.Tokens.Length), StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.Tokens.Length)
            .Select(candidate => candidate.Title)
            .FirstOrDefault();
        parentTitle ??= cleanedFolderTitle;
        var extraType = GetExtraType(mediaFile, itemTitle);
        return new PlexExtraInfo(parentTitle, extraType);
    }

    private static string[] GetNameTokens(string value) => NameTokenRegex().Matches(value).Select(match => match.Value).ToArray();

    private static string CleanExtraParentTitle(string folderTitle)
    {
        var normalized = folderTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').Trim();
        return ExtraParentYearRegex().Replace(normalized, "").Trim();
    }

    private static string GetExtraType(string mediaFile, string itemTitle)
    {
        var text = $"{Path.GetFileNameWithoutExtension(mediaFile)} {itemTitle}";
        if (TrailerNameRegex().IsMatch(text)) return "Trailer";
        if (FeaturetteNameRegex().IsMatch(text)) return "Featurette";
        if (BehindScenesNameRegex().IsMatch(text)) return "Behind The Scenes";
        if (InterviewNameRegex().IsMatch(text)) return "Interview";
        if (DeletedScenesNameRegex().IsMatch(text)) return "Deleted Scene";
        if (SceneNameRegex().IsMatch(text)) return "Scene";
        if (ShortNameRegex().IsMatch(text)) return "Short";
        return "Extra";
    }

    private static string? GetMediaFile(XElement node) => node.Element("Media")?.Element("Part")?.Attribute("file")?.Value;

    private async Task AddSeasonItemsAsync(MediaItem show, XElement showNode, CancellationToken cancellationToken)
    {
        var ratingKey = showNode.Attribute("ratingKey")?.Value;
        if (string.IsNullOrWhiteSpace(ratingKey)) return;
        var seasonsUrl = BuildServerUri($"library/metadata/{Uri.EscapeDataString(ratingKey)}/children");
        var seasons = await GetPagedElementsAsync(_ => seasonsUrl, element => element.Name.LocalName == "Directory", cancellationToken);
        foreach (var season in seasons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seasonKey = season.Attribute("ratingKey")?.Value;
            var index = season.Attribute("index")?.Value;
            if (string.IsNullOrWhiteSpace(seasonKey) || string.IsNullOrWhiteSpace(index)) continue;
            var episodesUrl = BuildServerUri($"library/metadata/{Uri.EscapeDataString(seasonKey)}/children");
            var episodes = await GetPagedElementsAsync(_ => episodesUrl, element => element.Name.LocalName == "Video", cancellationToken);
            var folder = episodes
                .Select(episode => episode.Element("Media")?.Element("Part")?.Attribute("file")?.Value)
                .Where(file => !string.IsNullOrWhiteSpace(file))
                .Select(file => Path.GetDirectoryName(file!)).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var seasonItem = new MediaItem
            {
                RatingKey = seasonKey,
                Title = show.Title,
                Year = show.Year,
                Type = $"Season {index}",
                SeasonNumber = index,
                TargetPath = RemapPath(folder),
                Guid = show.Guid,
                ImdbId = show.ImdbId,
                TmdbId = show.TmdbId,
                TvdbId = show.TvdbId,
                NfoPath = show.NfoPath,
                PosterAssetUrl = show.PosterAssetUrl,
                Content = MakeContent(show) + $"season: {index}{Environment.NewLine}",
                Selected = true
            };
            seasonItem.Status = File.Exists(Path.Combine(seasonItem.TargetPath, ".plexmatch")) ? "Exists" : "New";
            _items.Add(seasonItem);
        }
    }

    private static string GetGuid(XElement node)
    {
        var id = node.Elements("Guid").Select(element => element.Attribute("id")?.Value).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return id ?? node.Attribute("guid")?.Value ?? "";
    }

    private static string GetProviderId(XElement node, string provider)
    {
        foreach (var value in node.Elements("Guid").Select(element => element.Attribute("id")?.Value)
                     .Append(node.Attribute("guid")?.Value).Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (!value!.Contains(provider, StringComparison.OrdinalIgnoreCase)) continue;
            var identifier = value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..];
            identifier = identifier.Split('?', '#')[0].Trim('/');
            identifier = identifier[(identifier.LastIndexOf('/') + 1)..];
            if (provider == "imdb" && identifier.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return identifier;
            if (provider != "imdb" && long.TryParse(identifier, out _)) return identifier;
        }
        return "";
    }

    private string RemapPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path ?? "";
        var mapping = (RootPathBox.Text ?? "").Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                var separator = line.IndexOf(" : ", StringComparison.Ordinal);
                if (separator <= 0) return (PlexRoot: "", LocalRoot: "");
                return (PlexRoot: line[..separator].Trim().TrimEnd('/', '\\'), LocalRoot: line[(separator + 3)..].Trim().TrimEnd('/', '\\'));
            })
            .Where(pair => pair.PlexRoot.Length > 0 && pair.LocalRoot.Length > 0 && IsPathWithinRoot(path, pair.PlexRoot))
            .OrderByDescending(pair => pair.PlexRoot.Length)
            .FirstOrDefault();
        var mappedPath = string.IsNullOrEmpty(mapping.PlexRoot) || string.IsNullOrEmpty(mapping.LocalRoot)
            ? path
            : Path.Combine(mapping.LocalRoot, path[mapping.PlexRoot.Length..].TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar));
        return mappedPath;
    }

    private string ResolveLocalDirectory(string path)
    {
        if (Directory.Exists(path)) return path;
        if (_resolvedPathCache.TryGetValue(path, out var cached)) return cached;

        var relative = Path.GetRelativePath(Path.GetPathRoot(path) ?? "", path);
        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady && drive.DriveType != DriveType.CDRom))
        {
            try
            {
                var candidate = Path.Combine(drive.RootDirectory.FullName, relative);
                if (Directory.Exists(candidate)) return _resolvedPathCache[path] = candidate;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var directoryName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(directoryName)) return path;
        _directoryNameIndex ??= BuildDirectoryNameIndex();
        if (_directoryNameIndex.TryGetValue(directoryName, out var matches) && matches.Count == 1)
            return _resolvedPathCache[path] = matches[0];
        return _resolvedPathCache[path] = path;
    }

    private static Dictionary<string, List<string>> BuildDirectoryNameIndex()
    {
        const int maxDirectoriesPerDrive = 50000;
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in DriveInfo.GetDrives()
                     .Where(drive => drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
                     .OrderBy(drive => string.Equals(drive.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)))
        {
            var pending = new Queue<string>();
            pending.Enqueue(drive.RootDirectory.FullName);
            var visited = 0;
            while (pending.Count > 0 && visited < maxDirectoriesPerDrive)
            {
                var current = pending.Dequeue();
                try
                {
                    foreach (var directory in Directory.EnumerateDirectories(current))
                    {
                        visited++;
                        var info = new DirectoryInfo(directory);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (!index.TryGetValue(info.Name, out var paths)) index[info.Name] = paths = [];
                        paths.Add(info.FullName);
                        if (!IsSystemDirectory(info.Name)) pending.Enqueue(info.FullName);
                        if (visited >= maxDirectoriesPerDrive) break;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return index;
    }

    private static bool IsSystemDirectory(string name) =>
        name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ProgramData", StringComparison.OrdinalIgnoreCase);

    private void SetLibraryRootMappings(IReadOnlyCollection<LibrarySection> libraries)
    {
        if (_rootMappingsManuallyEdited) return;
        var roots = libraries.SelectMany(library => library.RootPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
        var mappings = roots.Select(path => $"{path} : {(Directory.Exists(path) ? path : "")}");
        _settingLibraryRootMappings = true;
        try { RootPathBox.Text = string.Join(Environment.NewLine, mappings); }
        finally { _settingLibraryRootMappings = false; }
    }

    private static bool IsPathWithinRoot(string? path, string? root) =>
        !string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(root) &&
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length || path[root.Length] is '/' or '\\');

    private void RootPath_Changed(object sender, TextChangedEventArgs e)
    {
        if (_settingLibraryRootMappings) return;
        _rootMappingsManuallyEdited = RootPathBox.Text.Trim().Length > 0;
    }

    private void Library_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowSelectedLibraryFolders();
        if (LibraryBox.SelectedItem is not LibrarySection section) return;
        StatusText.Text = section.RootPaths.Count == 0
            ? $"{section.Title}: Plex did not report any folders."
            : $"{section.Title}: {section.RootPaths.Count} folder(s).";
    }

    private void LibraryBox_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not ComboBox comboBox || comboBox.IsDropDownOpen) return;
        comboBox.IsDropDownOpen = true;
        e.Handled = true;
    }

    private void ShowSelectedLibraryFolders()
    {
        if (LibraryBox.SelectedItem is not LibrarySection library)
        {
            LibraryFoldersList.ItemsSource = null;
            return;
        }
        LibraryFoldersList.ItemsSource = library.RootPaths.Select(GetFolderDisplayName).ToList();
    }

    private static string GetFolderDisplayName(string path)
    {
        var normalizedPath = path.TrimEnd('/', '\\').Replace('\\', '/');
        var separator = normalizedPath.LastIndexOf('/');
        return separator >= 0 ? normalizedPath[(separator + 1)..] : normalizedPath;
    }

    private static string MakeContent(MediaItem item)
    {
        var match = item.RelatedItem ?? item;
        var lines = new List<string>();
        if (item.RelatedItem is not null)
            lines.Add($"# Linked Plex match: {match.Title}{(match.Year.Length > 0 ? $" ({match.Year})" : "")}");
        if (item.IsExtra && item.ExtraType.Length > 0)
            lines.Add($"# Plex extra: {item.ExtraType} for {match.Title}");
        lines.Add($"title: {match.Title}");
        if (int.TryParse(match.Year, out _)) lines.Add($"year: {match.Year}");
        if (!string.IsNullOrWhiteSpace(match.ImdbId)) lines.Add($"imdbid: {match.ImdbId.Trim()}");
        if (!string.IsNullOrWhiteSpace(match.TmdbId)) lines.Add($"tmdbid: {match.TmdbId.Trim()}");
        if (!string.IsNullOrWhiteSpace(match.TvdbId)) lines.Add($"tvdbid: {match.TvdbId.Trim()}");
        if (!string.IsNullOrWhiteSpace(item.SeasonNumber)) lines.Add($"season: {item.SeasonNumber}");
        if (!string.IsNullOrWhiteSpace(match.Guid)) lines.Add($"guid: {match.Guid}");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private void LinkDetectedExtrasToLoadedItems()
    {
        foreach (var item in _items.Where(item => item.IsExtra && item.ExtraParentTitle.Length > 0))
        {
            var parentTokens = string.Join(' ', GetNameTokens(CleanExtraParentTitle(item.ExtraParentTitle)));
            var parent = _items.FirstOrDefault(candidate => !ReferenceEquals(candidate, item) && !candidate.IsExtra &&
                string.Equals(string.Join(' ', GetNameTokens(candidate.Title)), parentTokens, StringComparison.OrdinalIgnoreCase));
            item.RelatedItem = parent;
        }
    }

    private void UpdateRelatedMatchChoices(MediaItem item)
    {
        _loadingRelatedMatch = true;
        try
        {
            RelatedMatchBox.ItemsSource = new[] { new RelatedMatchOption(null) }
                .Concat(_items.Where(candidate => !ReferenceEquals(candidate, item)).Select(candidate => new RelatedMatchOption(candidate)))
                .ToList();
            RelatedMatchBox.SelectedItem = RelatedMatchBox.Items.Cast<RelatedMatchOption>()
                .FirstOrDefault(choice => ReferenceEquals(choice.Item, item.RelatedItem));
        }
        finally { _loadingRelatedMatch = false; }
    }

    private void RelatedMatch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingRelatedMatch || ItemsGrid.SelectedItem is not MediaItem item) return;
        item.RelatedItem = (RelatedMatchBox.SelectedItem as RelatedMatchOption)?.Item;
        _loadingProviderIds = true;
        var match = item.RelatedItem ?? item;
        ImdbIdBox.Text = match.ImdbId;
        TmdbIdBox.Text = match.TmdbId;
        TvdbIdBox.Text = match.TvdbId;
        ImdbIdBox.IsEnabled = item.RelatedItem is null;
        TmdbIdBox.IsEnabled = item.RelatedItem is null;
        TvdbIdBox.IsEnabled = item.RelatedItem is null;
        _loadingProviderIds = false;
        item.Content = MakeContent(item);
        PreviewText.Text = item.Content;
    }

    private static string MakeMusicDetails(MediaItem item, string trackPath, AudioTags tags)
    {
        var lines = new List<string>
        {
            $"artist: {item.Artist}",
            $"album artist (Plex): {item.AlbumArtist}",
            $"album: {item.Album}",
            $"title: {item.Title}",
            $"track number (Plex): {item.TrackNumber}",
            $"file: {Path.GetFileName(trackPath)}"
        };
        if (int.TryParse(item.Year, out _)) lines.Add($"year: {item.Year}");
        lines.Add($"Embedded tags: title={ValueOrMissing(tags.Title)}, artist={ValueOrMissing(tags.Artist)}, album={ValueOrMissing(tags.Album)}, album artist={ValueOrMissing(tags.AlbumArtist)}, year={ValueOrMissing(tags.Year)}, track={ValueOrMissing(tags.Track)}");
        if (item.StoreLinks.Count > 0) lines.AddRange(item.StoreLinks.Select(link => $"NFO URL ({link.Source}): {link.Url}"));
        if (!string.IsNullOrWhiteSpace(item.Guid)) lines.Add($"Plex guid: {item.Guid}");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static string ValueOrMissing(string value) => string.IsNullOrWhiteSpace(value) ? "missing" : value;

    private static string GetMusicDiagnostics(MediaItem item, AudioTags tags)
    {
        var missing = new List<string>();
        if (tags.Title.Length == 0) missing.Add("title");
        if (tags.Artist.Length == 0) missing.Add("artist");
        if (tags.Album.Length == 0) missing.Add("album");
        if (tags.AlbumArtist.Length == 0) missing.Add("album artist");
        if (tags.Year.Length == 0) missing.Add("year");
        if (tags.Track.Length == 0) missing.Add("track number");
        var mismatches = new List<string>();
        if (tags.Title.Length > 0 && !tags.Title.Equals(item.Title, StringComparison.OrdinalIgnoreCase)) mismatches.Add("title");
        if (tags.Artist.Length > 0 && item.Artist.Length > 0 && !tags.Artist.Equals(item.Artist, StringComparison.OrdinalIgnoreCase)) mismatches.Add("artist");
        if (tags.Album.Length > 0 && item.Album.Length > 0 && !tags.Album.Equals(item.Album, StringComparison.OrdinalIgnoreCase)) mismatches.Add("album");
        if (tags.AlbumArtist.Length > 0 && item.AlbumArtist.Length > 0 && !tags.AlbumArtist.Equals(item.AlbumArtist, StringComparison.OrdinalIgnoreCase)) mismatches.Add("album artist");
        if (tags.Year.Length > 0 && item.Year.Length > 0 && !tags.Year.Equals(item.Year, StringComparison.OrdinalIgnoreCase)) mismatches.Add("year");
        if (tags.Track.Length > 0 && item.TrackNumber.Length > 0 && !tags.Track.Split('/')[0].TrimStart('0').Equals(item.TrackNumber.TrimStart('0'), StringComparison.OrdinalIgnoreCase)) mismatches.Add("track number");
        var parts = new List<string>();
        if (missing.Count > 0) parts.Add("Missing " + string.Join(", ", missing));
        if (mismatches.Count > 0) parts.Add("Differs: " + string.Join(", ", mismatches));
        return parts.Count == 0 ? "Tags OK" : string.Join("; ", parts);
    }

    private void ProviderId_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loadingProviderIds || ItemsGrid.SelectedItem is not MediaItem item) return;
        item.ImdbId = ImdbIdBox.Text.Trim();
        item.TmdbId = TmdbIdBox.Text.Trim();
        item.TvdbId = TvdbIdBox.Text.Trim();
        item.Content = MakeContent(item);
        PreviewText.Text = item.Content;
    }

    private bool MatchesLibrarySearch(object value)
    {
        if (_searchTerms.Length == 0) return true;
        if (value is not MediaItem item) return false;
        var searchableFields = new[]
        {
            item.Title, item.Artist, item.AlbumArtist, item.Album, item.Year, item.Type, item.EditionTitle,
            item.RatingKey, item.Guid, item.ImdbId, item.TmdbId, item.TvdbId, item.PlexImdbId,
            item.PlexTmdbId, item.PlexTvdbId, item.NfoImdbId, item.NfoTmdbId, item.NfoTvdbId,
            item.PlexMatchStatus, item.Status, item.TargetPath, item.MediaFile, item.NfoPath, item.StoreUrl, item.Content
        };
        var searchText = string.Join('\n', searchableFields.Concat(item.StoreLinks.SelectMany(link => new[] { link.Source, link.Url })));
        return _searchTerms.All(term => searchText.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private void SearchItems_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            StatusText.Text = "Load a Plex library before searching its items.";
            return;
        }
        _searchTerms = LibrarySearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _itemsView.Refresh();
        var matches = _itemsView.Cast<MediaItem>().ToList();
        CountLabel.Text = $"{matches.Count} / {_items.Count}";
        ItemsGrid.SelectedIndex = -1;
        if (matches.Count > 0)
        {
            ItemsGrid.SelectedItem = matches[0];
            StatusText.Text = $"Found {matches.Count} item(s). Selected {matches[0].Title}.";
        }
        else StatusText.Text = "No loaded Plex items match that search.";
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        LibrarySearchBox.Clear();
        _searchTerms = [];
        _itemsView.Refresh();
        CountLabel.Text = $"{_items.Count} item(s)";
        ItemsGrid.SelectedIndex = -1;
        if (_items.Count > 0) ItemsGrid.SelectedItem = _items[0];
        StatusText.Text = "Search cleared.";
    }

    private void LibrarySearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        SearchItems_Click(sender, e);
    }

    private async void ItemsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item) return;
        _localPosterPath = "";
        PosterChoicesBox.ItemsSource = null;
        PosterUrlBox.Text = item.PosterAssetUrl;
        _loadingNfoLinks = true;
        NfoLinksBox.ItemsSource = item.StoreLinks;
        NfoLinksBox.SelectedIndex = item.StoreLinks.Count > 0 ? 0 : -1;
        NfoSourceUrlBox.Text = item.StoreLinks.Count > 0 ? item.StoreLinks[0].Url : item.StoreUrl;
        _loadingNfoLinks = false;
        _loadingNfoLinks = true;
        NfoFilesBox.ItemsSource = item.NfoCandidates.Select(path => new NfoFileChoice(path)).ToList();
        NfoFilesBox.SelectedItem = item.NfoCandidates.FirstOrDefault(path => string.Equals(path, item.NfoPath, StringComparison.OrdinalIgnoreCase)) is { } nfoPath
            ? NfoFilesBox.Items.Cast<NfoFileChoice>().FirstOrDefault(choice => string.Equals(choice.Path, nfoPath, StringComparison.OrdinalIgnoreCase)) : null;
        NfoFileStatus.Text = item.NfoCandidates.Count > 1 ? $"{item.NfoCandidates.Count} found" : item.NfoCandidates.Count == 0 ? "None found" : "";
        _loadingNfoLinks = false;
        PosterPreviewImage.Source = null;
        _loadingProviderIds = true;
        var match = item.RelatedItem ?? item;
        ImdbIdBox.Text = match.ImdbId;
        TmdbIdBox.Text = match.TmdbId;
        TvdbIdBox.Text = match.TvdbId;
        ImdbIdBox.IsEnabled = item.RelatedItem is null;
        TmdbIdBox.IsEnabled = item.RelatedItem is null;
        TvdbIdBox.IsEnabled = item.RelatedItem is null;
        _loadingProviderIds = false;
        UpdateRelatedMatchChoices(item);
        EditionBox.Text = item.EditionTitle;
        EditionBox.IsEnabled = item.Type == "Movie";
        PreviewText.Text = item.Content;
        var posterDbTask = _posterDbPaneAutoOpen && (item.Type == "Movie" || item.IsShow)
            ? LoadPosterDbChoicesForItemAsync(item) : Task.CompletedTask;
        await LoadPosterChoicesForItemAsync(item);
        await posterDbTask;
    }

    private static string GetPosterDbItemKey(MediaItem item) => $"{item.Type}:{item.RatingKey}";

    private async Task LoadPosterDbChoicesForItemAsync(MediaItem item)
    {
        var key = GetPosterDbItemKey(item);
        var searchUri = GetPosterDbSearchUri(item);
        ShowPosterDbPane(item, searchUri);
        DisplayPosterDbPosters(item, []);
        PosterDbResultCount.Text = $"Loading posters for {item.Title}…";
        try
        {
            StatusText.Text = $"Loading ThePosterDB for {item.Title}…";
            if (!_posterDbResults.TryGetValue(key, out var posters))
            {
                posters = await FindThePosterDbPostersAsync(item);
                _posterDbResults[key] = posters;
            }
            if (!ReferenceEquals(ItemsGrid.SelectedItem, item)) return;
            DisplayPosterDbPosters(item, posters);
            StatusText.Text = posters.Count == 0
                ? $"ThePosterDB is open for {item.Title}; no posters were found."
                : $"Loaded {posters.Count} ThePosterDB posters for {item.Title}. Select one to preview it, then Apply to Plex.";
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(ItemsGrid.SelectedItem, item)) StatusText.Text = $"ThePosterDB search failed for {item.Title}: {ex.Message}";
        }
    }

    private void DisplayPosterDbPosters(MediaItem item, List<PosterSearchResult> posters)
    {
        _loadingPosterDbResults = true;
        _posterDbPosterChoices.Clear();
        foreach (var poster in posters) _posterDbPosterChoices.Add(poster);
        PosterDbResultCount.Text = posters.Count == 0 ? $"No posters found for {item.Title}." : $"{posters.Count} posters for {item.Title} — select one to preview.";
        PosterDbPostersBox.SelectedItem = null;
        _loadingPosterDbResults = false;
    }

    private async void PosterDbPosters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPosterDbResults || ItemsGrid.SelectedItem is not MediaItem item || PosterDbPostersBox.SelectedItem is not PosterSearchResult poster) return;
        try
        {
            using var response = await _http.GetAsync(poster.AssetUrl, CancellationToken.None);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > 25 * 1024 * 1024) throw new InvalidOperationException("The selected poster is larger than 25 MB.");
            var imageBytes = await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
            if (imageBytes.Length > 25 * 1024 * 1024) throw new InvalidOperationException("The selected poster is larger than 25 MB.");
            if (!ReferenceEquals(ItemsGrid.SelectedItem, item) || !ReferenceEquals(PosterDbPostersBox.SelectedItem, poster)) return;
            _localPosterPath = "";
            PosterUrlBox.Text = poster.AssetUrl;
            SetPosterPreview(imageBytes);
            StatusText.Text = $"Selected {poster.Title} from ThePosterDB. Choose Apply to set it in Plex.";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowPosterDbPane(MediaItem item, Uri searchUri)
    {
        PosterDbHeading.Text = $"ThePosterDB — {item.Title}";
        _pendingPosterDbUri = searchUri;
        if (_posterDbPageVisible && _posterDbBrowserReady && PosterDbBrowser.CoreWebView2 is { } core && !string.Equals(core.Source, searchUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            core.Navigate(searchUri.AbsoluteUri);
        if (_posterDbPaneVisible) return;
        _posterDbPaneAutoOpen = true;
        _posterDbPaneVisible = true;
        ExpandWindowForPosterPane();
        PosterDbPanel.BeginAnimation(WidthProperty, null);
        PosterDbPanel.Width = 0;
        var animation = new System.Windows.Media.Animation.DoubleAnimation(0, _posterDbPaneWidth, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        animation.Completed += (_, _) =>
        {
            PosterDbPanel.BeginAnimation(WidthProperty, null);
            PosterDbPanel.Width = _posterDbPaneWidth;
        };
        PosterDbPanel.BeginAnimation(WidthProperty, animation);
    }

    private void ExpandWindowForPosterPane()
    {
        var workArea = SystemParameters.WorkArea;
        const double fixedColumnsWidth = 370 + 16 + 640 + 12 + 44;
        var paneMaximum = Math.Max(460, workArea.Width - fixedColumnsWidth);
        _posterDbPaneWidth = Math.Clamp(_posterDbPaneWidth, 560, Math.Max(560, Math.Min(1000, paneMaximum)));
        var requiredWidth = fixedColumnsWidth + _posterDbPaneWidth;
        if (Width < requiredWidth && workArea.Width >= requiredWidth) Width = requiredWidth;
        if (Width > workArea.Width) Width = workArea.Width;
        Left = Math.Clamp(Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
    }

    private void PosterDbResize_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        PosterDbPanel.BeginAnimation(WidthProperty, null);
        _posterDbPaneWidth = Math.Clamp(PosterDbPanel.Width - e.HorizontalChange, 560, 1000);
        PosterDbPanel.Width = _posterDbPaneWidth;
    }

    private void PosterDbResize_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => SaveSettings();

    private void ClosePosterDbPanel_Click(object sender, RoutedEventArgs e)
    {
        _posterDbPaneVisible = false;
        _posterDbPaneAutoOpen = false;
        var animation = new System.Windows.Media.Animation.DoubleAnimation(PosterDbPanel.ActualWidth, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
        };
        animation.Completed += (_, _) =>
        {
            PosterDbPanel.BeginAnimation(WidthProperty, null);
            PosterDbPanel.Width = 0;
        };
        PosterDbPanel.BeginAnimation(WidthProperty, animation);
        SaveSettings();
    }

    private void PosterDbBack_Click(object sender, RoutedEventArgs e)
    {
        if (PosterDbBrowser.CoreWebView2?.CanGoBack == true) PosterDbBrowser.CoreWebView2.GoBack();
    }

    private void PosterDbForward_Click(object sender, RoutedEventArgs e)
    {
        if (PosterDbBrowser.CoreWebView2?.CanGoForward == true) PosterDbBrowser.CoreWebView2.GoForward();
    }

    private void PosterDbRefresh_Click(object sender, RoutedEventArgs e) => PosterDbBrowser.CoreWebView2?.Reload();

    private void PosterDbPageToggle_Click(object sender, RoutedEventArgs e)
    {
        _posterDbPageVisible = !_posterDbPageVisible;
        PosterDbAddressPanel.Visibility = _posterDbPageVisible ? Visibility.Visible : Visibility.Collapsed;
        PosterDbBrowser.Visibility = _posterDbPageVisible ? Visibility.Visible : Visibility.Collapsed;
        PosterDbAddressRow.Height = _posterDbPageVisible ? GridLength.Auto : new GridLength(0);
        PosterDbPageRow.Height = _posterDbPageVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PosterDbGalleryRow.Height = _posterDbPageVisible ? new GridLength(3, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        PosterDbPageToggleButton.Content = _posterDbPageVisible ? "Hide page" : "Show page";
        var navigationVisibility = _posterDbPageVisible ? Visibility.Visible : Visibility.Collapsed;
        PosterDbBackButton.Visibility = navigationVisibility;
        PosterDbForwardButton.Visibility = navigationVisibility;
        PosterDbRefreshButton.Visibility = navigationVisibility;
        if (_posterDbPageVisible)
        {
            if (!_posterDbBrowserReady) _ = InitializePosterDbBrowserAsync();
            else if (_pendingPosterDbUri is { } uri && PosterDbBrowser.CoreWebView2 is { } core && !string.Equals(core.Source, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                core.Navigate(uri.AbsoluteUri);
        }
        UpdatePosterDbBrowserNavigationState();
    }

    private async void PosterDbBrowser_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializePosterDbBrowserAsync();
    }

    private async Task InitializePosterDbBrowserAsync()
    {
        if (_posterDbBrowserReady || _posterDbBrowserInitializing) return;
        _posterDbBrowserInitializing = true;
        try
        {
            await PosterDbBrowser.EnsureCoreWebView2Async();
            var core = PosterDbBrowser.CoreWebView2;
            core.NavigationCompleted += (_, _) => UpdatePosterDbBrowserNavigationState();
            core.HistoryChanged += (_, _) => UpdatePosterDbBrowserNavigationState();
            _posterDbBrowserReady = true;
            await ApplyPosterDbScrollbarThemeAsync();
            if (_posterDbPageVisible && _pendingPosterDbUri is { } uri) core.Navigate(uri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"ThePosterDB browser could not start: {ex.Message}";
        }
        finally { _posterDbBrowserInitializing = false; }
    }

    private void UpdatePosterDbBrowserNavigationState()
    {
        if (PosterDbBrowser.CoreWebView2 is not { } core)
        {
            PosterDbBackButton.IsEnabled = false;
            PosterDbForwardButton.IsEnabled = false;
            return;
        }
        PosterDbAddressBox.Text = core.Source;
        PosterDbBackButton.IsEnabled = _posterDbPageVisible && core.CanGoBack;
        PosterDbForwardButton.IsEnabled = _posterDbPageVisible && core.CanGoForward;
    }

    private async Task ApplyPosterDbScrollbarThemeAsync()
    {
        var dark = EffectiveTheme == "Dark";
        if (PosterDbBrowser.CoreWebView2 is not { } core) return;
        var track = dark ? "#171a21" : "#e8ebf1";
        var thumb = dark ? "#555d6d" : "#a0a9b7";
        var hover = dark ? "#727d90" : "#7d899a";
        var arrow = dark ? "#e2e7f0" : "#303846";
        var css = $"html,body{{scrollbar-color:{thumb} {track};}}::-webkit-scrollbar{{width:13px;height:13px;}}::-webkit-scrollbar-track{{background:{track};}}::-webkit-scrollbar-thumb{{background:{thumb};border:2px solid {track};border-radius:8px;}}::-webkit-scrollbar-thumb:hover{{background:{hover};}}::-webkit-scrollbar-button{{display:block;width:13px;height:13px;background-color:{track};}}::-webkit-scrollbar-corner{{background:{track};}}";
        var script = $"(()=>{{let s=document.getElementById('pmg-scrollbars');if(!s){{s=document.createElement('style');s.id='pmg-scrollbars';(document.head||document.documentElement).appendChild(s);}}s.textContent={JsonSerializer.Serialize(css)};document.documentElement.style.colorScheme='{(dark ? "dark" : "light")}';}})();";
        try
        {
            if (_posterDbScrollbarScriptId is not null) core.RemoveScriptToExecuteOnDocumentCreated(_posterDbScrollbarScriptId);
            _posterDbScrollbarScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
            await core.ExecuteScriptAsync(script);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }

    private static Uri GetPosterDbSearchUri(MediaItem item)
    {
        var section = item.IsShow ? "shows" : "movies";
        return new Uri($"https://theposterdb.com/search?page=1&term={Uri.EscapeDataString(item.Title)}&section={section}");
    }

    private async Task LoadPosterChoicesForItemAsync(MediaItem item)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        var ratingKey = string.IsNullOrWhiteSpace(item.PosterRatingKey) ? item.RatingKey : item.PosterRatingKey;
        if (ratingKey.Length == 0) return;
        try
        {
            var posters = await FetchPosterChoicesAsync(ratingKey);
            if (!ReferenceEquals(ItemsGrid.SelectedItem, item)) return;
            PosterChoicesBox.ItemsSource = posters;
            PosterChoicesBox.SelectedItem = posters.FirstOrDefault(poster => poster.Selected);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(ItemsGrid.SelectedItem, item))
                StatusText.Text = $"Selected {item.Title}; Plex poster choices could not be loaded: {ex.Message}";
        }
    }

    private string GetNfoRules(bool isShow) => isShow ? ShowNfoRulesBox.Text : MovieNfoRulesBox.Text;

    private static void ApplyNfo(MediaItem item, NfoMetadata nfo)
    {
        item.NfoImdbId = nfo.ImdbId;
        item.NfoTmdbId = nfo.TmdbId;
        item.NfoTvdbId = nfo.TvdbId;
        if (!string.IsNullOrWhiteSpace(nfo.ImdbId)) item.ImdbId = nfo.ImdbId;
        if (!string.IsNullOrWhiteSpace(nfo.TmdbId)) item.TmdbId = nfo.TmdbId;
        if (!string.IsNullOrWhiteSpace(nfo.TvdbId)) item.TvdbId = nfo.TvdbId;
        item.NfoPath = nfo.FilePath;
        item.PosterAssetUrl = nfo.PosterAssetUrl;
        item.StoreUrl = nfo.StoreUrl;
        item.StoreLinks = nfo.Links;
        var plexIds = new[] { item.PlexImdbId, item.PlexTmdbId, item.PlexTvdbId };
        var nfoIds = new[] { nfo.ImdbId, nfo.TmdbId, nfo.TvdbId };
        var comparable = Enumerable.Range(0, plexIds.Length).Where(index => plexIds[index].Length > 0 && nfoIds[index].Length > 0).ToArray();
        if (comparable.Any(index => !plexIds[index].Equals(nfoIds[index], StringComparison.OrdinalIgnoreCase)))
            item.PlexMatchStatus = "Mismatch: Plex IDs";
        else if (comparable.Length > 0)
            item.PlexMatchStatus = "Matches NFO";
        else if (plexIds.Any(id => id.Length > 0) || item.Guid.StartsWith("plex://", StringComparison.OrdinalIgnoreCase))
            item.PlexMatchStatus = "Matched (unverified)";
        else
            item.PlexMatchStatus = "Not matched";
        item.ShouldSkipExistingMatch = item.PlexMatchStatus is "Matches NFO" or "Matched (unverified)";
    }

    private void SkipExistingMatches_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        if (SkipExistingMatchesCheck.IsChecked == true)
            foreach (var item in _items.Where(item => item.ShouldSkipExistingMatch)) item.Selected = false;
        SaveSettings();
    }

    private async void SetEdition_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item || item.Type != "Movie")
        {
            MessageBox.Show("Select a movie first. Plex editions apply to movies.", "Movie edition", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var edition = EditionBox.Text.Trim();
        if (edition.Length == 0)
        {
            MessageBox.Show("Choose or enter an edition name, such as IMAX or Director's Cut.", "Movie edition", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            SetBusy(true, $"Setting Plex edition for {item.Title}…");
            var uri = BuildServerUri($"library/metadata/{Uri.EscapeDataString(item.RatingKey)}?editionTitle.value={Uri.EscapeDataString(edition)}&editionTitle.locked=1");
            using var request = new HttpRequestMessage(HttpMethod.Put, uri);
            request.Headers.TryAddWithoutValidation("X-Plex-Token", _token);
            AddPlexIdentityHeaders(request);
            using var response = await _http.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(CancellationToken.None);
                throw new HttpRequestException($"Plex returned {(int)response.StatusCode} while setting the edition. {body}");
            }
            item.EditionTitle = edition;
            StatusText.Text = $"Plex edition set to {edition} for {item.Title}.";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private void NfoFile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingNfoLinks || ItemsGrid.SelectedItem is not MediaItem item || NfoFilesBox.SelectedItem is not NfoFileChoice choice) return;
        item.ImdbId = item.PlexImdbId; item.TmdbId = item.PlexTmdbId; item.TvdbId = item.PlexTvdbId;
        ApplyNfo(item, NfoMetadataReader.Read(item.TargetPath, item.MediaFile, item.IsShow, choice.Path, GetNfoRules(item.IsShow)));
        _loadingProviderIds = true;
        ImdbIdBox.Text = item.ImdbId; TmdbIdBox.Text = item.TmdbId; TvdbIdBox.Text = item.TvdbId;
        _loadingProviderIds = false;
        _loadingNfoLinks = true;
        NfoLinksBox.ItemsSource = item.StoreLinks;
        NfoLinksBox.SelectedIndex = item.StoreLinks.Count > 0 ? 0 : -1;
        NfoSourceUrlBox.Text = item.StoreLinks.Count > 0 ? item.StoreLinks[0].Url : item.StoreUrl;
        _loadingNfoLinks = false;
        PosterUrlBox.Text = item.PosterAssetUrl;
        item.Content = item.Type.Contains("track", StringComparison.OrdinalIgnoreCase)
            ? MakeMusicDetails(item, item.MediaFile, AudioTagReader.Read(item.MediaFile)) : MakeContent(item);
        PreviewText.Text = item.Content;
    }

    private void NfoLink_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingNfoLinks && NfoLinksBox.SelectedItem is NfoLink link) NfoSourceUrlBox.Text = link.Url;
    }

    private void PosterUrl_Changed(object sender, TextChangedEventArgs e)
    {
        if (PosterUrlBox.IsLoaded) _localPosterPath = "";
    }

    private async void ChoosePosterImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose poster image", Filter = "Image files|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var bytes = await File.ReadAllBytesAsync(dialog.FileName, CancellationToken.None);
            if (bytes.Length > 25 * 1024 * 1024) throw new InvalidOperationException("Choose an image smaller than 25 MB.");
            PosterUrlBox.Text = "";
            _localPosterPath = dialog.FileName;
            SetPosterPreview(bytes);
            StatusText.Text = $"Selected local poster: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void PreviewPoster_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            byte[] bytes;
            if (_localPosterPath.Length > 0 && File.Exists(_localPosterPath)) bytes = await File.ReadAllBytesAsync(_localPosterPath, CancellationToken.None);
            else
            {
                if (!TryGetPosterAssetUri(out var uri)) throw new InvalidOperationException("Paste a direct ThePosterDB asset URL or choose a local image first.");
                using var response = await _http.GetAsync(uri, CancellationToken.None);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > 25 * 1024 * 1024) throw new InvalidOperationException("Poster image is larger than 25 MB.");
                bytes = await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
            }
            SetPosterPreview(bytes);
            StatusText.Text = "Poster preview loaded.";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void SetPosterPreview(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.DecodePixelHeight = 300; image.EndInit(); image.Freeze();
        PosterPreviewImage.Source = image;
    }

    private bool TryGetPosterAssetUri(out Uri uri)
    {
        if (Uri.TryCreate(PosterUrlBox.Text.Trim(), UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps &&
            string.Equals(parsed.Host, "theposterdb.com", StringComparison.OrdinalIgnoreCase) && parsed.AbsolutePath.StartsWith("/api/assets/", StringComparison.OrdinalIgnoreCase) &&
            parsed.AbsolutePath["/api/assets/".Length..].Trim('/').Length > 0 && parsed.UserInfo.Length == 0)
        { uri = parsed; return true; }
        uri = null!; return false;
    }

    private void FindImdb_Click(object sender, RoutedEventArgs e) => OpenProviderSearch("https://www.imdb.com/find/?q=", "IMDb");
    private void FindTmdb_Click(object sender, RoutedEventArgs e) => OpenProviderSearch("https://www.themoviedb.org/search?query=", "The Movie Database");
    private void FindTvdb_Click(object sender, RoutedEventArgs e) => OpenProviderSearch("https://thetvdb.com/search?query=", "TheTVDB");
    private async void FindPosterDb_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item)
        {
            MessageBox.Show("Select a movie or TV show first.", "ThePosterDB", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShowPosterDbPane(item, GetPosterDbSearchUri(item));

        try
        {
            SetBusy(true, $"Searching ThePosterDB for {item.Title}…");
            var key = GetPosterDbItemKey(item);
            if (!_posterDbResults.TryGetValue(key, out var posters))
            {
                posters = await FindThePosterDbPostersAsync(item);
                _posterDbResults[key] = posters;
            }
            DisplayPosterDbPosters(item, posters);
            StatusText.Text = posters.Count == 0
                ? $"No ThePosterDB posters found for {item.Title}."
                : $"Loaded {posters.Count} posters for {item.Title}. Select one in the ThePosterDB pane to preview it.";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private async Task<List<PosterSearchResult>> FindThePosterDbPostersAsync(MediaItem item)
    {
        static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        static string StripHtml(string value) => System.Net.WebUtility.HtmlDecode(HtmlTagRegex().Replace(value, " ")).Trim();

        var searchUri = GetPosterDbSearchUri(item);
        var searchHtml = await GetPosterDbPageAsync(searchUri);
        var targets = new List<(string Url, string Title)>();
        foreach (Match match in PosterSearchLinkRegex().Matches(searchHtml))
        {
            var label = StripHtml(match.Groups["label"].Value);
            var targetTitle = TrailingYearRegex().Replace(label, "").Trim();
            var yearMatch = PosterYearRegex().Match(label);
            if (!string.Equals(Normalize(targetTitle), Normalize(item.Title), StringComparison.Ordinal)) continue;
            if (item.Year.Length > 0 && yearMatch.Success && yearMatch.Groups["year"].Value != item.Year) continue;
            var url = match.Groups["url"].Value;
            if (targets.All(target => !target.Url.Equals(url, StringComparison.OrdinalIgnoreCase))) targets.Add((url, label));
        }

        if (targets.Count == 0)
        {
            foreach (Match match in PosterSearchLinkRegex().Matches(searchHtml))
            {
                var label = StripHtml(match.Groups["label"].Value);
                var targetTitle = TrailingYearRegex().Replace(label, "").Trim();
                if (!string.Equals(Normalize(targetTitle), Normalize(item.Title), StringComparison.Ordinal)) continue;
                var url = match.Groups["url"].Value;
                if (targets.All(target => !target.Url.Equals(url, StringComparison.OrdinalIgnoreCase))) targets.Add((url, label));
            }
        }

        var results = new List<PosterSearchResult>();
        var seenAssets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var pageUri = new Uri(target.Url);
            var pageCount = 0;
            while (true)
            {
                pageCount++;
                if (pageCount > 100) throw new InvalidOperationException("ThePosterDB returned more than 100 poster pages for one title; stopping to avoid an excessive scan.");
                StatusText.Text = $"Loading {target.Title} posters (page {pageCount})…";
                var html = await GetPosterDbPageAsync(pageUri);
                var markers = PosterIdRegex().Matches(html);
                for (var index = 0; index < markers.Count; index++)
                {
                    var marker = markers[index];
                    var containerStart = html.LastIndexOf("col-6 col-lg-2", marker.Index, StringComparison.OrdinalIgnoreCase);
                    var nextContainer = index + 1 < markers.Count
                        ? html.LastIndexOf("col-6 col-lg-2", markers[index + 1].Index, StringComparison.OrdinalIgnoreCase)
                        : html.IndexOf("col-6 col-lg-2", marker.Index + marker.Length, StringComparison.OrdinalIgnoreCase);
                    var start = containerStart >= 0 ? containerStart : Math.Max(0, marker.Index - 6000);
                    var end = nextContainer > start ? nextContainer : Math.Min(html.Length, marker.Index + 6000);
                    var card = html[start..end];
                    var assetId = marker.Groups["id"].Value;
                    if (!seenAssets.Add(assetId)) continue;
                    var titleMatch = PosterCardTitleRegex().Match(card);
                    var uploaderMatch = PosterUploaderRegex().Match(card);
                    var imageMatches = PosterImageRegex().Matches(card);
                    var thumbnail = imageMatches.Cast<Match>().Select(match => match.Groups["url"].Value)
                        .LastOrDefault(url => url.StartsWith("https://images.theposterdb.com/", StringComparison.OrdinalIgnoreCase));
                    if (thumbnail is null) continue;
                    var posterTitle = titleMatch.Success ? StripHtml(titleMatch.Groups["title"].Value) : target.Title;
                    var uploader = uploaderMatch.Success ? StripHtml(uploaderMatch.Groups["name"].Value) : "Unknown contributor";
                    results.Add(new PosterSearchResult(assetId, posterTitle, uploader, thumbnail));
                }

                var nextMatch = PosterNextLinkRegex().Match(html);
                if (!nextMatch.Success) break;
                pageUri = Uri.TryCreate(nextMatch.Groups["url"].Value, UriKind.Absolute, out var nextUri)
                    ? nextUri : new Uri(pageUri, nextMatch.Groups["url"].Value);
            }
        }
        return results;
    }

    private async Task<string> GetPosterDbPageAsync(Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.TryAddWithoutValidation("User-Agent", "PlexMatchGenerator/1.0");
        using var response = await _http.SendAsync(request, CancellationToken.None);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"ThePosterDB returned {(int)response.StatusCode} {response.ReasonPhrase} while searching for posters.");
        return await response.Content.ReadAsStringAsync(CancellationToken.None);
    }

    private void OpenNfoSource_Click(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(NfoSourceUrlBox.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            MessageBox.Show("The selected item has no valid web URL in its NFO file.", "NFO source URL", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private async void ApplyPoster_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item)
        {
            MessageBox.Show("Select a Plex library item first.", "ThePosterDB", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var localImage = _localPosterPath.Length > 0 && File.Exists(_localPosterPath);
        if (!localImage && !TryGetPosterAssetUri(out _))
        {
            MessageBox.Show("Paste a direct ThePosterDB asset URL, such as https://theposterdb.com/api/assets/12345.", "Invalid poster URL", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _token = TokenBox.Password.Trim();
            if (string.IsNullOrWhiteSpace(_token)) throw new InvalidOperationException("Sign in to Plex before applying a poster.");
            SetBusy(true, $"Applying poster to {item.Title}…");
            var posterRatingKey = string.IsNullOrWhiteSpace(item.PosterRatingKey) ? item.RatingKey : item.PosterRatingKey;
            var previousKeys = (await FetchPosterChoicesAsync(posterRatingKey)).Select(poster => poster.RatingKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var posterUri = localImage ? null : GetPosterAssetUri();
            var requestUri = BuildServerUri($"library/metadata/{Uri.EscapeDataString(posterRatingKey)}/posters" + (posterUri is null ? "" : $"?url={Uri.EscapeDataString(posterUri.AbsoluteUri)}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
            request.Headers.TryAddWithoutValidation("X-Plex-Token", _token);
            AddPlexIdentityHeaders(request);
            if (localImage)
            {
                var imageBytes = await File.ReadAllBytesAsync(_localPosterPath, CancellationToken.None);
                if (imageBytes.Length > 25 * 1024 * 1024) throw new InvalidOperationException("Choose an image smaller than 25 MB.");
                request.Content = new ByteArrayContent(imageBytes);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(GetImageContentType(_localPosterPath));
            }
            using var response = await _http.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                var details = await response.Content.ReadAsStringAsync(CancellationToken.None);
                throw new HttpRequestException($"Plex returned {(int)response.StatusCode} {response.ReasonPhrase}. {details}");
            }
            item.Status = "Poster applied";
            var posters = await FetchPosterChoicesAsync(posterRatingKey);
            PosterChoicesBox.ItemsSource = posters;
            var uploaded = posters.FirstOrDefault(poster => !previousKeys.Contains(poster.RatingKey));
            var target = uploaded ?? posters.FirstOrDefault(poster => poster.Selected);
            if (target is not null)
            {
                PosterChoicesBox.SelectedItem = target;
                await SelectPosterAsync(posterRatingKey, target);
                StatusText.Text = $"Poster uploaded and selected for {item.Title}.";
            }
            else StatusText.Text = $"Poster uploaded for {item.Title}; refresh posters to select it.";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private async void LoadPosters_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item) return;
        try
        {
            var key = string.IsNullOrWhiteSpace(item.PosterRatingKey) ? item.RatingKey : item.PosterRatingKey;
            var posters = await FetchPosterChoicesAsync(key);
            PosterChoicesBox.ItemsSource = posters;
            PosterChoicesBox.SelectedItem = posters.FirstOrDefault(poster => poster.Selected);
            StatusText.Text = $"Loaded {posters.Count} Plex poster choices for {item.Title}.";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void SetPoster_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item || PosterChoicesBox.SelectedItem is not PlexPosterChoice poster) return;
        try
        {
            var key = string.IsNullOrWhiteSpace(item.PosterRatingKey) ? item.RatingKey : item.PosterRatingKey;
            await SelectPosterAsync(key, poster);
            foreach (var choice in PosterChoicesBox.Items.OfType<PlexPosterChoice>()) choice.Selected = choice == poster;
            PosterChoicesBox.Items.Refresh();
            item.Status = "Poster selected";
            StatusText.Text = $"Selected Plex poster for {item.Title}.";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task<List<PlexPosterChoice>> FetchPosterChoicesAsync(string ratingKey)
    {
        var xml = await GetXmlAsync(BuildServerUri($"library/metadata/{Uri.EscapeDataString(ratingKey)}/posters"), cancellationToken: CancellationToken.None);
        return xml.Root?.Elements("Photo").Select(photo => new PlexPosterChoice(
            photo.Attribute("ratingKey")?.Value ?? photo.Attribute("key")?.Value ?? "",
            $"{photo.Attribute("provider")?.Value ?? "Plex"} — {photo.Attribute("ratingKey")?.Value ?? photo.Attribute("key")?.Value ?? "poster"}",
            string.Equals(photo.Attribute("selected")?.Value, "1", StringComparison.OrdinalIgnoreCase)))
            .Where(poster => poster.RatingKey.Length > 0).ToList() ?? [];
    }

    private async Task SelectPosterAsync(string ratingKey, PlexPosterChoice poster)
    {
        var uri = BuildServerUri($"library/metadata/{Uri.EscapeDataString(ratingKey)}/posters?url={Uri.EscapeDataString(poster.RatingKey)}");
        using var request = new HttpRequestMessage(HttpMethod.Put, uri);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", _token);
        AddPlexIdentityHeaders(request);
        using var response = await _http.SendAsync(request, CancellationToken.None);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Plex returned {(int)response.StatusCode} while selecting the poster.");
    }

    private Uri GetPosterAssetUri()
    {
        if (!TryGetPosterAssetUri(out var uri)) throw new InvalidOperationException("Paste a direct ThePosterDB asset URL.");
        return uri;
    }

    private static string GetImageContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".gif" => "image/gif", ".bmp" => "image/bmp", ".tif" or ".tiff" => "image/tiff", _ => "image/jpeg"
    };

    private void ValidateFolder_Click(object sender, RoutedEventArgs e)
    {
        var folderDialog = new OpenFolderDialog { Title = "Choose a media folder to validate", Multiselect = false };
        if (folderDialog.ShowDialog(this) != true) return;
        var rows = new List<ValidationRow>();
        foreach (var path in EnumerateFilesSafe(folderDialog.FolderName))
        {
            var extension = Path.GetExtension(path);
            if (extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase)) rows.Add(ValidateNfo(path));
            else if (IsSupportedMusicFile(path)) rows.Add(ValidateAudio(path));
        }
        var saveDialog = new SaveFileDialog
        {
            Title = "Save validation report", Filter = "CSV report|*.csv|Text report|*.txt", DefaultExt = ".csv",
            FileName = $"PlexMatch-validation-{DateTime.Now:yyyyMMdd-HHmmss}.csv", InitialDirectory = folderDialog.FolderName
        };
        if (saveDialog.ShowDialog(this) != true) return;
        var output = saveDialog.FilterIndex == 1
            ? "Type,Path,Status,Details" + Environment.NewLine + string.Join(Environment.NewLine, rows.Select(row => string.Join(",", Csv(row.Type), Csv(row.Path), Csv(row.Status), Csv(row.Details))))
            : string.Join(Environment.NewLine, rows.Select(row => $"{row.Status}: {row.Path}{Environment.NewLine}  {row.Details}"));
        File.WriteAllText(saveDialog.FileName, output, new UTF8Encoding(false));
        StatusText.Text = $"Validation report: {rows.Count} entries, {rows.Count(row => row.Status != "OK")} need review. Saved {saveDialog.FileName}";
        PreviewHeading.Text = "Validation report summary";
        PreviewText.Text = string.Join(Environment.NewLine, rows.Take(250).Select(row => $"{row.Status,-10} {row.Type,-7} {row.Path} — {row.Details}"));
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] files; string[] directories;
            try { files = Directory.GetFiles(directory); directories = Directory.GetDirectories(directory); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }
            foreach (var file in files) yield return file;
            foreach (var child in directories) pending.Push(child);
        }
    }

    private static ValidationRow ValidateNfo(string path)
    {
        try
        {
            var document = XDocument.Load(path);
            var nfo = NfoMetadataReader.Read(Path.GetDirectoryName(path)!, null, false, path);
            var missing = new List<string>();
            if (nfo.ImdbId.Length == 0 && nfo.TmdbId.Length == 0 && nfo.TvdbId.Length == 0) missing.Add("no IMDb/TMDB/TVDB ID");
            if (nfo.Links.Count == 0) missing.Add("no web URLs");
            foreach (var element in document.Descendants().Where(element => element.Name.LocalName is "file" or "path"))
            {
                var value = element.Value.Trim();
                if (Path.IsPathRooted(value) && !File.Exists(value) && !Directory.Exists(value)) missing.Add($"referenced path is missing: {value}");
            }
            return new("NFO", path, missing.Count == 0 ? "OK" : "Review", missing.Count == 0 ? $"IDs and {nfo.Links.Count} URL(s) found" : string.Join("; ", missing));
        }
        catch (System.Xml.XmlException ex) { return new("NFO", path, "Review", $"Malformed XML: {ex.Message}"); }
        catch (IOException ex) { return new("NFO", path, "Review", ex.Message); }
        catch (UnauthorizedAccessException ex) { return new("NFO", path, "Review", ex.Message); }
    }

    private static ValidationRow ValidateAudio(string path)
    {
        var tags = AudioTagReader.Read(path);
        var missing = new List<string>();
        if (tags.Title.Length == 0) missing.Add("title");
        if (tags.Artist.Length == 0) missing.Add("artist");
        if (tags.Album.Length == 0) missing.Add("album");
        if (tags.AlbumArtist.Length == 0) missing.Add("album artist");
        if (tags.Year.Length == 0) missing.Add("year");
        if (tags.Track.Length == 0) missing.Add("track number");
        return new("Audio", path, missing.Count == 0 ? "OK" : "Review", missing.Count == 0 ? "Required tags are present" : "Missing " + string.Join(", ", missing));
    }

    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private async void SuggestMetadata_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item || item.Type is not ("Movie" or "TV show"))
        {
            MessageBox.Show("Select a movie or TV show first.", "Plex metadata suggestions", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            SetBusy(true, $"Finding Plex metadata matches for {item.Title}…");
            var type = item.Type == "Movie" ? 1 : 2;
            var payload = JsonSerializer.Serialize(new
            {
                type,
                title = item.Title,
                year = int.TryParse(item.Year, out var year) ? year : (int?)null,
                filename = item.MediaFile,
                manual = 1
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildServerUri("library/metadata/matches?manual=1"));
            request.Headers.TryAddWithoutValidation("X-Plex-Token", _token);
            AddPlexIdentityHeaders(request);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Plex returned {(int)response.StatusCode} while looking up metadata matches.");
            await using var stream = await response.Content.ReadAsStreamAsync(CancellationToken.None);
            var xml = await XDocument.LoadAsync(stream, LoadOptions.None, CancellationToken.None);
            var suggestions = xml.Root?.Descendants().Where(node => node.Name.LocalName is "Video" or "Directory")
                .Select(node =>
                {
                    var imdbId = GetProviderId(node, "imdb");
                    var tmdbId = GetProviderId(node, "tmdb");
                    var tvdbId = GetProviderId(node, "tvdb");
                    var candidateGuid = GetGuid(node);
                    var matchesPlex = MatchesPlexMatch(item, imdbId, tmdbId, tvdbId, candidateGuid);
                    var score = CalculateMatchConfidence(item, node.Attribute("title")?.Value ?? "", node.Attribute("year")?.Value ?? "");
                    if (matchesPlex) score = Math.Max(score, 95);
                    return new MetadataSuggestion(node.Attribute("title")?.Value ?? "(untitled)", node.Attribute("year")?.Value ?? "",
                        imdbId, tmdbId, tvdbId, candidateGuid, score, matchesPlex);
                })
                .Where(candidate => candidate.ImdbId.Length + candidate.TmdbId.Length + candidate.TvdbId.Length > 0)
                .OrderByDescending(candidate => candidate.ConfidenceScore).ThenByDescending(candidate => candidate.MatchesPlex).ToList() ?? [];
            if (suggestions.Count == 0) { StatusText.Text = "Plex returned no candidates with IMDb, TMDB, or TVDB IDs."; return; }
            var dialog = CreateSuggestionDialog(suggestions);
            if (dialog.ShowDialog() == true && dialog.Tag is MetadataSuggestion selected)
            {
                _loadingProviderIds = true;
                if (selected.ImdbId.Length > 0) ImdbIdBox.Text = item.ImdbId = selected.ImdbId;
                if (selected.TmdbId.Length > 0) TmdbIdBox.Text = item.TmdbId = selected.TmdbId;
                if (selected.TvdbId.Length > 0) TvdbIdBox.Text = item.TvdbId = selected.TvdbId;
                _loadingProviderIds = false;
                item.Content = MakeContent(item); PreviewText.Text = item.Content;
                StatusText.Text = $"Applied reviewed metadata suggestion: {selected.Title} ({selected.Year}).";
            }
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private static int CalculateMatchConfidence(MediaItem item, string candidateTitle, string candidateYear)
    {
        static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var score = Normalize(candidateTitle) == Normalize(item.Title) ? 70 : 0;
        if (item.Year.Length > 0 && candidateYear == item.Year) score += 30;
        else if (item.Year.Length > 0 && int.TryParse(candidateYear, out var candidate) && int.TryParse(item.Year, out var target) && Math.Abs(candidate - target) == 1) score += 10;
        return score;
    }

    private static bool MatchesPlexMatch(MediaItem item, string imdbId, string tmdbId, string tvdbId, string candidateGuid) =>
        (item.PlexImdbId.Length > 0 && item.PlexImdbId.Equals(imdbId, StringComparison.OrdinalIgnoreCase)) ||
        (item.PlexTmdbId.Length > 0 && item.PlexTmdbId.Equals(tmdbId, StringComparison.OrdinalIgnoreCase)) ||
        (item.PlexTvdbId.Length > 0 && item.PlexTvdbId.Equals(tvdbId, StringComparison.OrdinalIgnoreCase)) ||
        (item.Guid.Length > 0 && item.Guid.Equals(candidateGuid, StringComparison.OrdinalIgnoreCase));

    private Window CreateSuggestionDialog(IReadOnlyList<MetadataSuggestion> suggestions)
    {
        var dialog = new Window
        {
            Title = "Review Plex metadata suggestions", Owner = this, Width = 850, Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush")
        };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var apply = new Button { Content = "Apply selected IDs", IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
        var grid = new DataGrid { ItemsSource = suggestions, AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single, Margin = new Thickness(0, 0, 0, 8) };
        grid.Columns.Add(new DataGridTextColumn { Header = "Title", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.Title)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Year", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.Year)), Width = 60 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Confidence", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.Confidence)), Width = 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Plex match", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.PlexMatchStatus)), Width = 160 });
        grid.Columns.Add(new DataGridTextColumn { Header = "IMDb", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.ImdbId)), Width = 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "TMDB", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.TmdbId)), Width = 90 });
        grid.Columns.Add(new DataGridTextColumn { Header = "TVDB", Binding = new System.Windows.Data.Binding(nameof(MetadataSuggestion.TvdbId)), Width = 90 });
        apply.Click += (_, _) => { if (grid.SelectedItem is MetadataSuggestion suggestion) { dialog.Tag = suggestion; dialog.DialogResult = true; } };
        buttons.Children.Add(cancel); buttons.Children.Add(apply); DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        var hint = new TextBlock { Text = "Suggestions are ranked by Plex. The Plex match column flags candidates whose IDs agree with this item's current Plex match. Review the edition before applying.", Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(hint, Dock.Top); panel.Children.Add(hint); panel.Children.Add(grid);
        dialog.Content = panel; return dialog;
    }

    private void OpenProviderSearch(string searchUrl, string providerName)
    {
        if (ItemsGrid.SelectedItem is not MediaItem item)
        {
            MessageBox.Show("Select a library item first.", providerName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var searchTitle = string.IsNullOrWhiteSpace(item.Album) ? item.Title : $"{item.Artist} {item.Album}";
        var query = Uri.EscapeDataString($"{searchTitle} {item.Year}".Trim());
        Process.Start(new ProcessStartInfo(searchUrl + query) { UseShellExecute = true });
    }

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) return;
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
            if (settings is null) return;
            var workArea = SystemParameters.WorkArea;
            if (settings.WindowWidth >= MinWidth) Width = Math.Min(settings.WindowWidth, workArea.Width);
            if (settings.WindowHeight >= MinHeight) Height = Math.Min(settings.WindowHeight, workArea.Height);
            if (settings.WindowLeft >= 0 && settings.WindowTop >= 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = Math.Clamp(settings.WindowLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
                Top = Math.Clamp(settings.WindowTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
            }
            if (settings.WindowMaximized) WindowState = WindowState.Maximized;
            _posterDbPaneWidth = Math.Clamp(settings.PosterPaneWidth, 560, 1000);
            _posterDbPaneAutoOpen = settings.PosterPaneOpen;
            ServerUrlBox.Text = settings.ServerUrl;
            ProductBox.Text = settings.Product;
            DeviceBox.Text = settings.Device;
            PlatformBox.Text = settings.Platform;
            ClientIdBox.Text = settings.ClientIdentifier;
            MovieNfoRulesBox.Text = settings.MovieNfoRules;
            ShowNfoRulesBox.Text = settings.ShowNfoRules;
            SkipExistingMatchesCheck.IsChecked = settings.SkipExistingMatches;
            var overwrite = settings.OverwriteBehavior switch { "Back up and replace" => 1, "Replace" => 2, _ => 0 };
            OverwriteBehaviorBox.SelectedIndex = overwrite;
            _selectedTheme = settings.Theme is "Light" or "Dark" ? settings.Theme : "System";
            UpdateThemeMenuChecks();
            if (settings.ProtectedToken.Length > 0) TokenBox.Password = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(settings.ProtectedToken), null, DataProtectionScope.CurrentUser));
        }
        catch { StatusText.Text = "Saved settings could not be read. Enter your connection details again."; }
        finally { _loadingSettings = false; }
    }

    private void SaveSettings()
    {
        var overwrite = (OverwriteBehaviorBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Skip";
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) bounds = new Rect(Left, Top, Width, Height);
        var settings = new AppSettings(ServerUrlBox.Text.Trim(), ProductBox.Text.Trim(), DeviceBox.Text.Trim(), PlatformBox.Text.Trim(), ClientIdBox.Text.Trim(), "", SelectedTheme, overwrite, MovieNfoRulesBox.Text, ShowNfoRulesBox.Text, SkipExistingMatchesCheck.IsChecked == true)
        {
            WindowWidth = bounds.Width,
            WindowHeight = bounds.Height,
            WindowLeft = bounds.Left,
            WindowTop = bounds.Top,
            WindowMaximized = WindowState == WindowState.Maximized,
            PosterPaneWidth = _posterDbPaneWidth,
            PosterPaneOpen = _posterDbPaneAutoOpen
        };
        if (SaveTokenCheck.IsChecked == true && _token.Length > 0)
            settings = settings with { ProtectedToken = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(_token), null, DataProtectionScope.CurrentUser)) };
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, SettingsJsonOptions));
    }

    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlexMatchGenerator", "settings.json");

    private string SelectedTheme => _selectedTheme;
    private string EffectiveTheme => SelectedTheme == "System" ? (IsSystemDarkMode() ? "Dark" : "Light") : SelectedTheme;

    private static bool IsSystemDarkMode()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int lightTheme && lightTheme == 0;
    }

    private void SystemThemeChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (SelectedTheme != "System") return;
        Dispatcher.BeginInvoke(() => ApplySelectedTheme());
    }

    private void ThemeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem || menuItem.Tag is not string theme) return;
        _selectedTheme = theme;
        UpdateThemeMenuChecks();
        ApplySelectedTheme();
        if (!_loadingSettings && IsLoaded) SaveSettings();
    }

    private void OverwriteBehavior_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingSettings && IsLoaded) SaveSettings();
    }

    private void SaveNfoRules_Click(object sender, RoutedEventArgs e)
    {
        if (!_loadingSettings && IsLoaded) SaveSettings();
    }

    private void ApplySelectedTheme()
    {
        ((App)Application.Current).ApplyTheme(EffectiveTheme);
        ApplyNativeTitleBarTheme();
        if (PosterDbBrowser is not null && _posterDbBrowserReady) _ = ApplyPosterDbScrollbarThemeAsync();
    }

    private void UpdateThemeMenuChecks()
    {
        LightThemeMenuItem.IsChecked = SelectedTheme == "Light";
        DarkThemeMenuItem.IsChecked = SelectedTheme == "Dark";
        SystemThemeMenuItem.IsChecked = SelectedTheme == "System";
    }

    private void ApplyNativeTitleBarTheme()
    {
        var windowHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (windowHandle == IntPtr.Zero) return;
        var useDarkMode = EffectiveTheme == "Dark" ? 1 : 0;
        var result = DwmSetWindowAttribute(windowHandle, 20, ref useDarkMode, (uint)Marshal.SizeOf<int>());
        if (result != 0) _ = DwmSetWindowAttribute(windowHandle, 19, ref useDarkMode, (uint)Marshal.SizeOf<int>());
    }

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref int attributeValue, uint attributeSize);

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("\\s*\\(\\d{4}\\)\\s*$", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex TrailingYearRegex();

    [GeneratedRegex("\\s*\\(?\\d{4}\\)?\\s*$", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ExtraParentYearRegex();

    [GeneratedRegex("\\((?<year>\\d{4})\\)\\s*$", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PosterYearRegex();

    [GeneratedRegex("(?:^|[._\\s-])extras?(?:$|[._\\s-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ExtraFolderTokenRegex();

    [GeneratedRegex("[\\p{L}\\p{N}]+", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex NameTokenRegex();

    [GeneratedRegex(@"\b(trailer|teaser|promo)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex TrailerNameRegex();

    [GeneratedRegex(@"\b(featurettes?|making[ ._-]*of)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex FeaturetteNameRegex();

    [GeneratedRegex(@"\b(behind[ ._-]*the[ ._-]*scenes|bts)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex BehindScenesNameRegex();

    [GeneratedRegex(@"\binterviews?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex InterviewNameRegex();

    [GeneratedRegex(@"\bdeleted[ ._-]*scenes?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex DeletedScenesNameRegex();

    [GeneratedRegex(@"\bscenes?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex SceneNameRegex();

    [GeneratedRegex(@"\bshorts?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ShortNameRegex();

    [GeneratedRegex("<a\\b[^>]*href=[\\\"'](?<url>https://theposterdb\\.com/posters/\\d+)[\\\"'][^>]*>(?<label>.*?)</a>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PosterSearchLinkRegex();

    [GeneratedRegex("data-poster-id=['\\\"](?<id>\\d+)['\\\"]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex PosterIdRegex();

    [GeneratedRegex("poster-title-correction.*?<p[^>]*>(?<title>.*?)</p>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PosterCardTitleRegex();

    [GeneratedRegex("uploaded-by[^>]*>\\s*by\\s*<a[^>]*>(?<name>.*?)</a>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PosterUploaderRegex();

    [GeneratedRegex("<source\\b[^>]*srcset=[\\\"'](?<url>[^\\\"']+)[\\\"']", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PosterImageRegex();

    [GeneratedRegex("<a\\b[^>]*href=[\\\"'](?<url>[^\\\"']+)[\\\"'][^>]*rel=[\\\"']next[\\\"']", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PosterNextLinkRegex();

    private void SetBusy(bool busy, string? message = null)
    {
        ConnectButton.IsEnabled = !busy;
        SignInButton.IsEnabled = !busy;
        PreviewButton.IsEnabled = !busy && LibraryBox.Items.Count > 0;
        ApplyPosterButton.IsEnabled = !busy;
        if (message is not null) StatusText.Text = message;
    }

    private void CancelLoad_Click(object sender, RoutedEventArgs e) => _loadCancellation?.Cancel();

    private static void ShowError(Exception exception) => MessageBox.Show(exception.Message, "PlexMatch Generator", MessageBoxButton.OK, MessageBoxImage.Error);

    private static void ShowErrorWithDetails(Exception exception) => MessageBox.Show(exception.ToString(), "PlexMatch Generator — loading error", MessageBoxButton.OK, MessageBoxImage.Error);

}

public sealed record LibrarySection(string Key, string Title, string Type, IReadOnlyList<string> RootPaths)
{
    public override string ToString() => Title;
}

public sealed class MediaItem : System.ComponentModel.INotifyPropertyChanged
{
    private bool _selected;
    private string _status = "";
    private string _plexMatchStatus = "Not matched";
    private bool _shouldSkipExistingMatch;
    public string RatingKey { get; init; } = "";
    public string PosterRatingKey { get; init; } = "";
    public string Title { get; init; } = "";
    public string Year { get; init; } = "";
    public string Type { get; init; } = "";
    public string TargetPath { get; set; } = "";
    public string Guid { get; init; } = "";
    public string ImdbId { get; set; } = "";
    public string TmdbId { get; set; } = "";
    public string TvdbId { get; set; } = "";
    public string PlexImdbId { get; init; } = "";
    public string PlexTmdbId { get; init; } = "";
    public string PlexTvdbId { get; init; } = "";
    public string NfoImdbId { get; set; } = "";
    public string NfoTmdbId { get; set; } = "";
    public string NfoTvdbId { get; set; } = "";
    public string EditionTitle { get; set; } = "";
    public string PlexMatchStatus { get => _plexMatchStatus; set { _plexMatchStatus = value; PropertyChanged?.Invoke(this, new(nameof(PlexMatchStatus))); } }
    public bool ShouldSkipExistingMatch { get => _shouldSkipExistingMatch; set { _shouldSkipExistingMatch = value; PropertyChanged?.Invoke(this, new(nameof(ShouldSkipExistingMatch))); } }
    public string SeasonNumber { get; init; } = "";
    public string NfoPath { get; set; } = "";
    public IReadOnlyList<string> NfoCandidates { get; set; } = [];
    public string MediaFile { get; set; } = "";
    public bool IsShow { get; init; }
    public bool IsExtra { get; init; }
    public string ExtraParentTitle { get; init; } = "";
    public string ExtraType { get; init; } = "";
    public MediaItem? RelatedItem { get; set; }
    public string DisplayName => $"{Title}{(Year.Length > 0 ? $" ({Year})" : "")} — {Type}";
    public string NfoFound => string.IsNullOrWhiteSpace(NfoPath) ? "" : "Yes";
    public string PosterAssetUrl { get; set; } = "";
    public string StoreUrl { get; set; } = "";
    public IReadOnlyList<NfoLink> StoreLinks { get; set; } = [];
    public string StoreSource => StoreLinks.Count > 0 ? string.Join(", ", StoreLinks.Select(link => link.Source)) : Uri.TryCreate(StoreUrl, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase) : "";
    public string Artist { get; init; } = "";
    public string AlbumArtist { get; init; } = "";
    public string Album { get; init; } = "";
    public string TrackNumber { get; init; } = "";
    public string Content { get; set; } = "";
    public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
    public string Status { get => _status; set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); } }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed record RelatedMatchOption(MediaItem? Item)
{
    public string DisplayName => Item?.DisplayName ?? "No linked item";
}

public sealed record AppSettings(string ServerUrl, string Product, string Device, string Platform, string ClientIdentifier, string ProtectedToken, string Theme = "Light", string OverwriteBehavior = "Skip", string MovieNfoRules = "{media}.nfo;movie.nfo;video.nfo;album.nfo;{folder}.nfo", string ShowNfoRules = "tvshow.nfo;show.nfo;{folder}.nfo", bool SkipExistingMatches = false)
{
    public double WindowWidth { get; init; }
    public double WindowHeight { get; init; }
    public double WindowLeft { get; init; } = -1;
    public double WindowTop { get; init; } = -1;
    public bool WindowMaximized { get; init; }
    public double PosterPaneWidth { get; init; } = 560;
    public bool PosterPaneOpen { get; init; } = true;
}

public sealed record NfoFileChoice(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed record MetadataSuggestion(string Title, string Year, string ImdbId, string TmdbId, string TvdbId, string Guid, int ConfidenceScore, bool MatchesPlex)
{
    public string Confidence => ConfidenceScore >= 90 ? $"High ({ConfidenceScore}%)" : ConfidenceScore >= 60 ? $"Medium ({ConfidenceScore}%)" : $"Low ({ConfidenceScore}%)";
    public string PlexMatchStatus => MatchesPlex ? "Matches current Plex IDs" : "Different from current match";
}

public sealed record GenerationPlanEntry(MediaItem Item, string Path, string Action)
{
    public string Description => $"{Action,-22} {Item.Title} — {Path}";
}

public sealed record PlexExtraInfo(string ParentTitle, string Type);

public sealed record ValidationRow(string Type, string Path, string Status, string Details);

public sealed class PlexPosterChoice(string ratingKey, string title, bool selected)
{
    public string RatingKey { get; } = ratingKey;
    public string Title { get; } = title;
    public bool Selected { get; set; } = selected;
}

public sealed record PosterSearchResult(string AssetId, string Title, string Contributor, string ThumbnailUrl)
{
    public string AssetUrl => $"https://theposterdb.com/api/assets/{AssetId}";
    public string ContributorLabel => $"Uploaded by {Contributor}";
}
