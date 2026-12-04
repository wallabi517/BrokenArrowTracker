using System.Drawing.Drawing2D;
using System.Reflection;
using System.Net.Http.Json;

namespace BrokenArrowSquadTracker;

internal sealed class ReplayPreviewForm : Form
{
    private static readonly Color Canvas = Color.FromArgb(14, 17, 16);
    private static readonly Color Surface = Color.FromArgb(23, 27, 25);
    private static readonly Color Raised = Color.FromArgb(29, 34, 31);
    private static readonly Color Border = Color.FromArgb(57, 65, 60);
    private static readonly Color TextMain = Color.FromArgb(239, 241, 239);
    private static readonly Color Muted = Color.FromArgb(151, 160, 154);
    private static readonly Color Ally = Color.FromArgb(196, 220, 84);
    private static readonly Color Enemy = Color.FromArgb(224, 112, 96);

    private readonly ReplayMap map = new() { Dock = DockStyle.Fill };
    private readonly Label clock = LabelFor("00:00 / 00:00", 10, TextMain, true);
    private readonly Label matchTitle = LabelFor("리플레이를 선택하세요", 18, TextMain, true, new Point(4, 0));
    private readonly Label matchSubtitle = LabelFor("저장된 Broken Arrow 리플레이를 자동으로 찾습니다.", 9, Muted, false, new Point(5, 34));
    private readonly TrackBar timelineSlider = new() { Minimum = 0, Maximum = 0, Value = 0, TickStyle = TickStyle.None, Location = new Point(190, 14), Height = 38, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
    private readonly System.Windows.Forms.Timer replayTimer = new() { Interval = 50 };
    private readonly System.Diagnostics.Stopwatch playbackClock = new();
    private double playbackMs;
    private double playbackSpeed = 1;
    private bool updatingSlider;
    private readonly TrackerSettingsStore settings;
    private readonly Dictionary<long, Color> playerColors = new();
    private bool loading;
    private static readonly HttpClient UnitImageHttp = new()
    {
        BaseAddress = new Uri("https://johnjinhm.github.io/BA-ReCard/"),
        Timeout = TimeSpan.FromSeconds(8)
    };
    private readonly Dictionary<int, Image> unitImages = new();
    private readonly CancellationTokenSource imageLifetime = new();
    private readonly Dictionary<int, int> unitCategories = new();
    private readonly Dictionary<int, string> unitNames = new()
    {
        [169] = "Su-35S", [264] = "RQ-4 Global Hawk", [289] = "F-15EX Eagle II"
    };
    private sealed record UnitImageEntry(int Id, string? ThumbnailFileName, int CategoryType, int Type, string? Name);
    private sealed record UnitOption(int Id, string? Name, string? ReplaceUnitName);
    private readonly Dictionary<int, UnitOption> unitOptions = new()
    {
        [1677] = new(1677, "ATACMS", "M270A1 ATACMS")
    };
    private Button? playButton;
    private TableLayoutPanel? layoutRoot;
    private ReplayArchive? loadedReplay;

    public ReplayPreviewForm(TrackerSettingsStore settings)
    {
        this.settings = settings;
        Text = "Broken Arrow Player Tracker — 리플레이 분석 미리보기";
        BackColor = Canvas;
        ForeColor = TextMain;
        Font = new Font("Bahnschrift", 9.5f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1500, 920);
        MinimumSize = new Size(1200, 760);

        Controls.Add(BuildBody());
        replayTimer.Tick += (_, _) =>
        {
            playbackMs = Math.Min(timelineSlider.Maximum * 1000d,
                playbackMs + playbackClock.Elapsed.TotalMilliseconds * playbackSpeed);
            playbackClock.Restart();
            updatingSlider = true;
            timelineSlider.Value = (int)(playbackMs / 1000);
            updatingSlider = false;
            ShowFrame((long)playbackMs);
            if (timelineSlider.Value == timelineSlider.Maximum) StopPlayback();
        };
        Disposed += (_, _) =>
        {
            replayTimer.Dispose();
            imageLifetime.Cancel();
            imageLifetime.Dispose();
            foreach (var thumbnail in unitImages.Values) thumbnail.Dispose();
        };
        ShowReplayList();
    }

    private void ShowReplayList()
    {
        StopPlayback();
        if (layoutRoot is not null) layoutRoot.Hide();
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Canvas, Padding = new Padding(24) };
        var list = new ListBox { Dock = DockStyle.Fill, BackColor = Surface, ForeColor = TextMain };
        var status = new Label { Dock = DockStyle.Top, Height = 32, Text = settings.ReplayPath };
        string[] files = [];
        try
        {
            files = Directory.GetFiles(settings.ReplayPath, "*.replay.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
        }
        catch (IOException) { status.Text = "리플레이 폴더를 확인하세요. 설정에서 변경할 수 있습니다."; }
        catch (UnauthorizedAccessException) { status.Text = "리플레이 폴더에 접근할 수 없습니다."; }
        list.Items.AddRange(files.Select(path => Path.GetFileName(path)).ToArray());
        if (files.Length == 0 && status.Text == settings.ReplayPath)
            status.Text = $"리플레이 없음 · {settings.ReplayPath}";
        var open = MakeButton("선택한 리플레이 열기");
        open.Dock = DockStyle.Bottom;
        open.Enabled = files.Length > 0;
        async void OpenSelected(object? sender, EventArgs args)
        {
            if (list.SelectedIndex < 0 || loading) return;
            var path = files[list.SelectedIndex];
            panel.Enabled = false;
            await LoadReplayAsync(path);
            if (panel.IsDisposed) return;
            if (loadedReplay?.Path == path)
            {
                layoutRoot?.Show();
                panel.Dispose();
            }
            else
            {
                status.Text = matchSubtitle.Text;
                panel.Enabled = true;
            }
        }
        open.Click += OpenSelected;
        list.DoubleClick += OpenSelected;
        var browser = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        browser.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));
        browser.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
        browser.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        browser.Controls.Add(list, 0, 0);
        browser.Controls.Add(BuildReplayMatchDetails(list, files), 1, 0);
        panel.Controls.Add(browser);
        panel.Controls.Add(status);
        panel.Controls.Add(open);
        Controls.Add(panel);
        panel.BringToFront();
        if (files.Length > 0) list.SelectedIndex = 0;
    }

    private Control BuildReplayMatchDetails(ListBox list, string[] files)
    {
        var details = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(16),
            Margin = new Padding(12, 3, 3, 3), AutoScroll = true };
        var thumbnail = new PictureBox { Dock = DockStyle.Top, Height = 196, SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Canvas, Visible = false };
        var title = new Label { Dock = DockStyle.Top, Height = 42, Font = new Font("Bahnschrift SemiBold", 14f),
            TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Text = "리플레이를 선택하세요" };
        var summary = new Label { Dock = DockStyle.Top, Height = 112, ForeColor = TextMain };
        var analysis = new Panel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Visible = false };
        details.Controls.AddRange([analysis, summary, title, thumbnail]);
        CancellationTokenSource? selection = null;
        var cache = new Dictionary<long, ReplayMatchPage>();
        details.Disposed += (_, _) =>
        {
            selection?.Cancel();
            selection?.Dispose();
            thumbnail.Image?.Dispose();
        };
        list.SelectedIndexChanged += async (_, _) =>
        {
            selection?.Cancel();
            selection?.Dispose();
            selection = null;
            var previous = thumbnail.Image;
            thumbnail.Image = null;
            thumbnail.Tag = null;
            previous?.Dispose();
            thumbnail.Visible = false;
            analysis.Visible = false;
            while (analysis.Controls.Count > 0) analysis.Controls[0].Dispose();
            summary.Text = string.Empty;
            title.Text = "리플레이를 선택하세요";
            if (list.SelectedIndex < 0) return;
            var path = files[list.SelectedIndex];
            selection = new CancellationTokenSource();
            var token = selection.Token;
            title.Text = "리플레이 정보 확인 중…";
            ReplayMatchFile file;
            try
            {
                file = await Task.Run(() => ReplayMatchFile.Read(path), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                if (!token.IsCancellationRequested) title.Text = "리플레이 정보를 읽을 수 없습니다.";
                return;
            }
            if (token.IsCancellationRequested) return;
            Render(file, null, file.FightId is null ? "경기 ID 없음" : "팀 분석 불러오는 중…");
            if (file.FightId is not long id) return;
            try
            {
                if (!cache.TryGetValue(id, out var match))
                {
                    match = await ReplayMatchPage.FetchAsync(id, SteamIdentity.TryGetPersonaName(settings.SteamPath), token);
                    if (match is not null) cache[id] = match;
                }
                if (token.IsCancellationRequested) return;
                var hasAnalysis = match is { Players.Length: > 0 };
                Render(file, match, hasAnalysis ? null : "팀 분석 데이터 없음");
                if (hasAnalysis && match is not null)
                {
                    analysis.Controls.Add(BuildTeamAnalysis(match));
                    analysis.Visible = true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                if (!token.IsCancellationRequested) Render(file, null, "팀 분석을 불러올 수 없습니다.");
            }
        };
        return details;

        void Render(ReplayMatchFile file, ReplayMatchPage? match, string? status)
        {
            var mapId = match is { MapId: > 0 } ? match.MapId : file.MapId;
            var mapName = MapWinRateCatalog.FindByGameId(mapId) ?? file.MapName;
            var map = ReplayMapCatalog.Find(mapId, mapName);
            title.Text = ReplayMapCatalog.KoreanName(map?.Name ?? mapName);
            if (map is not null && !Equals(thumbnail.Tag, map.Slug))
            {
                using var stream = ReplayMapCatalog.OpenThumbnail(map);
                if (stream is not null)
                {
                    using var image = Image.FromStream(stream);
                    var previous = thumbnail.Image;
                    thumbnail.Image = new Bitmap(image);
                    thumbnail.Tag = map.Slug;
                    previous?.Dispose();
                    thumbnail.Visible = true;
                }
            }
            var alpha = match?.AlphaCountry ?? file.AlphaCountry ?? "미확인";
            var bravo = match?.BravoCountry ?? file.BravoCountry ?? "미확인";
            var result = match?.Winner switch
            {
                0 or 1 => $"{(match.Winner == 0 ? "Alpha" : "Bravo")} 승리" +
                    (match.LocalTeam is 0 or 1 ? (match.LocalTeam == match.Winner ? " · 내 팀 승리" : " · 내 팀 패배") : ""),
                _ => "승패 정보 없음"
            };
            var lines = new List<string> { $"Alpha {alpha}  vs  Bravo {bravo}", result };
            if (match is { AlphaPoints: int a, BravoPoints: int b }) lines.Add($"팀 점수  {a:N0} : {b:N0}");
            if ((match?.Duration ?? file.Duration) is double seconds && seconds is >= 0 and < 86400)
                lines.Add($"경기 시간  {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss}");
            if (match?.PlayedAt is { } date) lines.Add($"경기 일시  {date.ToLocalTime():yyyy-MM-dd HH:mm}");
            if (file.FightId is long id) lines.Add($"경기 ID  {id}");
            if (status is not null) lines.Add(status);
            summary.Text = string.Join(Environment.NewLine, lines);
            summary.Height = (summary.Font.Height + 3) * lines.Count + 8;
        }
    }

    private static Control BuildTeamAnalysis(ReplayMatchPage match)
    {
        var section = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var heading = LabelFor("팀 분석", 11, TextMain, true);
        heading.AutoSize = false;
        heading.Dock = DockStyle.Top;
        heading.Height = 30;
        section.Controls.AddRange([BuildTeam(1, "Bravo", match.BravoCountry, Enemy),
            BuildTeam(0, "Alpha", match.AlphaCountry, Ally), heading]);
        return section;

        Control BuildTeam(int team, string name, string? country, Color color)
        {
            var players = match.Players.Where(player => player.Team == team)
                .OrderByDescending(player => player.Destruction).ToArray();
            var teamTitle = new Label { Dock = DockStyle.Top, Height = 27, BackColor = Raised, ForeColor = color,
                Padding = new Padding(8, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft,
                Text = $"{name} {country} · {players.Length}명" + (match.Winner == team ? " · 승리" : "") };
            var grid = new DataGridView
            {
                Dock = DockStyle.Top, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
                BackgroundColor = Surface, GridColor = Border, BorderStyle = BorderStyle.None,
                EnableHeadersVisualStyles = false, ColumnHeadersHeight = 26,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ScrollBars = ScrollBars.Horizontal, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                DefaultCellStyle = new DataGridViewCellStyle { BackColor = Surface, ForeColor = TextMain,
                    SelectionBackColor = Raised, SelectionForeColor = TextMain, NullValue = "—",
                    Alignment = DataGridViewContentAlignment.MiddleRight },
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Raised, ForeColor = TextMain,
                    Alignment = DataGridViewContentAlignment.MiddleRight }
            };
            grid.RowTemplate.Height = 24;
            AddColumn("플레이어", 136, "", isName: true);
            AddColumn("K/D", 48, "0.00");
            AddColumn("격파", 62, "N0");
            AddColumn("손실", 62, "N0");
            AddColumn("피해량", 62, "N0");
            AddColumn("점령", 48, "N0");
            AddColumn("ELO 변화", 82, "+0.0;-0.0;0.0");
            AddColumn("투입", 63, "N0");
            AddColumn("환급", 63, "N0");
            AddColumn("아군에 보급", 94, "N0");
            AddColumn("아군에게 받은 보급", 126, "N0");
            AddColumn("주력 유닛", 190, "", isText: true);
            foreach (var player in players)
            {
                object?[] values = [player.Name, player.Kd, player.Destruction, player.Losses, player.Damage, player.Objectives,
                    player.RatingChange, player.Spawned, player.Refunded, player.SupplyToAllies, player.SupplyFromAllies, player.TopUnit];
                var row = grid.Rows[grid.Rows.Add()];
                for (var column = 0; column < values.Length; column++) row.Cells[column].Value = values[column];
            }
            if (players.Length > 0) grid.Sort(grid.Columns[2], System.ComponentModel.ListSortDirection.Descending);
            grid.CellFormatting += (_, args) =>
            {
                if (args.Value is double value && double.IsPositiveInfinity(value))
                {
                    args.Value = "∞";
                    args.FormattingApplied = true;
                }
            };
            grid.ClearSelection();
            grid.Height = grid.ColumnHeadersHeight + players.Length * grid.RowTemplate.Height + SystemInformation.HorizontalScrollBarHeight + 2;
            var panel = new Panel { Dock = DockStyle.Top, Height = teamTitle.Height + grid.Height + 8 };
            panel.Controls.AddRange([grid, teamTitle]);
            return panel;

            void AddColumn(string label, int width, string format, bool isName = false, bool isText = false)
            {
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = label, Width = width, Frozen = isName, ValueType = isName || isText ? typeof(string) : typeof(double),
                    SortMode = DataGridViewColumnSortMode.Automatic,
                    DefaultCellStyle = new DataGridViewCellStyle { Format = format, Alignment = isName || isText
                        ? DataGridViewContentAlignment.MiddleLeft : DataGridViewContentAlignment.MiddleRight }
                });
            }
        }
    }

    private Control BuildBody()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Canvas, Padding = new Padding(20, 16, 20, 18), ColumnCount = 3, RowCount = 3 };
        layoutRoot = root;
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));

        var title = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
        title.Controls.Add(matchTitle);
        title.Controls.Add(matchSubtitle);
        var file = MakeButton("리플레이 목록");
        file.Click += (_, _) => { if (!loading) ShowReplayList(); };
        file.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        file.Location = new Point(title.Width - 142, 5);
        title.Resize += (_, _) => file.Left = title.ClientSize.Width - file.Width - 4;
        title.Controls.Add(file);
        root.Controls.Add(title, 0, 0);
        root.SetColumnSpan(title, 3);

        root.Controls.Add(BuildMapPanel(), 1, 1);

        var timeline = BuildTimeline();
        root.Controls.Add(timeline, 0, 2);
        root.SetColumnSpan(timeline, 3);
        return root;
    }

    private async Task LoadReplayAsync(string path)
    {
        loading = true;
        matchSubtitle.Text = "리플레이 분석 중…";
        try
        {
            var replay = await Task.Run(() => ReplayArchiveReader.Read(path));
            if (IsDisposed) return;
            var definition = ReplayMapCatalog.Find(replay.MapId, replay.MapName)
                ?? throw new InvalidDataException($"지원 지도 목록에 없습니다. {replay.MapName} ({replay.MapId})");
            map.SetMap(definition);
            loadedReplay = replay;
            matchTitle.Text = ReplayMapCatalog.KoreanName(definition.Name);
            matchSubtitle.Text = $"{Path.GetFileName(path)} · 1초 탐색 · 위치는 체크포인트 기준";
            timelineSlider.Maximum = Math.Max(0, (int)Math.Ceiling(replay.DurationSeconds));
            timelineSlider.Value = 0;
            playerColors.Clear();
            ReplaceTeamPanels(replay);
            playbackMs = 0;
            ShowFrame(0);
            _ = LoadUnitImagesAsync(replay);
            _ = LoadUnitOptionsAsync();
            DiagnosticLog.Write("REPLAY", $"loaded={Path.GetFileName(path)} map={replay.MapName} frames={replay.Frames.Count} unitCounts=[{string.Join(',', replay.Frames.Select(frame => frame.Units.Count))}]");
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            matchTitle.Text = "리플레이를 읽을 수 없습니다";
            matchSubtitle.Text = ex.Message;
            DiagnosticLog.Write("REPLAY", $"load-failed={Path.GetFileName(path)} error={ex.Message}");
        }
        finally { loading = false; }
    }

    private async Task LoadUnitImagesAsync(ReplayArchive replay)
    {
        var token = imageLifetime.Token;
        try
        {
            var catalog = await UnitImageHttp.GetFromJsonAsync<UnitImageEntry[]>("data/tables/Units.json", token);
            if (catalog is null || IsDisposed || loadedReplay != replay) return;
            var ids = replay.Frames.SelectMany(frame => frame.Units).Concat(replay.UnitIdentities.Values)
                .Select(unit => unit.UnitTypeId).ToHashSet();
            foreach (var unit in catalog.Where(unit => ids.Contains(unit.Id)))
            {
                unitCategories[unit.Id] = unit.Type == 16 ? 6 : unit.Type == 8 ? 5 : unit.CategoryType;
                if (!string.IsNullOrWhiteSpace(unit.Name)) unitNames[unit.Id] = unit.Name;
            }
            map.Invalidate();
            var entries = catalog.Where(unit => ids.Contains(unit.Id) && !unitImages.ContainsKey(unit.Id) &&
                !string.IsNullOrWhiteSpace(unit.ThumbnailFileName)).DistinctBy(unit => unit.Id);
            foreach (var batch in entries.ToArray().Chunk(6))
            {
                await Task.WhenAll(batch.Select(async unit =>
                {
                    try
                    {
                        var path = string.Join("/", unit.ThumbnailFileName!.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
                        var bytes = await UnitImageHttp.GetByteArrayAsync($"assets/thumbnails/{path}.png", token);
                        if (IsDisposed || loadedReplay != replay || unitImages.ContainsKey(unit.Id)) return;
                        using var stream = new MemoryStream(bytes);
                        using var source = Image.FromStream(stream);
                        unitImages.Add(unit.Id, new Bitmap(source));
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ArgumentException) { }
                }));
                if (IsDisposed || loadedReplay != replay) return;
                map.Invalidate();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
    }

    private async Task LoadUnitOptionsAsync()
    {
        try
        {
            var options = await UnitImageHttp.GetFromJsonAsync<UnitOption[]>(
                "data/tables/Options.json", imageLifetime.Token);
            if (IsDisposed || options is null) return;
            foreach (var option in options) unitOptions.TryAdd(option.Id, option);
            map.Invalidate();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
    }

    private void ReplaceTeamPanels(ReplayArchive replay)
    {
        if (layoutRoot is null) return;
        foreach (var column in new[] { 0, 2 })
        {
            var old = layoutRoot.GetControlFromPosition(column, 1);
            if (old is not null) { layoutRoot.Controls.Remove(old); old.Dispose(); }
        }
        var allies = replay.Players.Values.Where(player => player.Team == 0).OrderBy(player => player.Id)
            .Select(player => (player.Name, "Alpha", "—")).ToArray();
        var enemies = replay.Players.Values.Where(player => player.Team == 1).OrderBy(player => player.Id)
            .Select(player => (player.Name, "Bravo", "—")).ToArray();
        layoutRoot.Controls.Add(BuildTeam("Alpha", Ally, allies, replay.Players.Values.Where(p => p.Team == 0).OrderBy(p => p.Id).Select(p => p.Id).ToArray()), 0, 1);
        layoutRoot.Controls.Add(BuildTeam("Bravo", Enemy, enemies, replay.Players.Values.Where(p => p.Team == 1).OrderBy(p => p.Id).Select(p => p.Id).ToArray()), 2, 1);
    }

    private void ShowFrame(long timeMs)
    {
        if (loadedReplay is null || loadedReplay.Frames.Count == 0) return;
        var frame = ReplayTimeline.At(loadedReplay, timeMs, id => unitCategories.GetValueOrDefault(id));
        map.SetReplayFrame(frame, loadedReplay.Players, playerColors, unitImages);
        map.UnitCategories = unitCategories;
        map.UnitNames = unitNames;
        map.UnitOptions = unitOptions;
        clock.Text = $"{FormatTime(timeMs / 1000d)} / {FormatTime(loadedReplay.DurationSeconds)}";
        matchSubtitle.Text = "기록된 좌표 사이의 이동은 추정값입니다. · 이미지 BA ReCard";
    }

    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss");

    private Control BuildMapPanel()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Margin = new Padding(12, 0, 12, 0) };
        panel.Paint += BorderPaint;
        panel.Controls.Add(map);
        var legend = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = Surface, Padding = new Padding(12, 9, 0, 0) };
        legend.Controls.AddRange(new Control[] { Legend("유닛 위치", Ally), Legend("손실", Enemy), Legend("포격", Color.FromArgb(226, 184, 91)), Legend("점령 변화", Color.FromArgb(122, 166, 191)) });
        panel.Controls.Add(legend);
        return panel;
    }

    private Control BuildTeam(string title, Color color, (string name, string faction, string score)[] players, long[]? ids = null)
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Margin = Padding.Empty };
        panel.Paint += BorderPaint;
        panel.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 3, BackColor = color });
        var heading = LabelFor(title + "  5명", 12, TextMain, true, new Point(16, 20));
        panel.Controls.Add(heading);
        var list = new TableLayoutPanel { Location = new Point(1, 58), Width = 248, Height = 450, ColumnCount = 1, RowCount = 5, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        for (var i = 0; i < 5; i++) list.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        for (var i = 0; i < players.Length; i++)
        {
            var p = players[i];
            var row = new Panel { Dock = DockStyle.Fill, BackColor = i == 0 ? Raised : Surface, Margin = Padding.Empty };
            row.Paint += (_, e) => e.Graphics.DrawLine(new Pen(Border), 14, row.Height - 1, row.Width - 14, row.Height - 1);
            var number = LabelFor((i + 1).ToString("00"), 9, color, true, new Point(14, 16));
            if (ids is not null)
            {
                var id = ids[i];
                Color[] palette = color == Ally
                    ? [Ally, Color.MediumAquamarine, Color.SkyBlue, Color.SeaGreen, Color.Turquoise]
                    : [Enemy, Color.SandyBrown, Color.Orchid, Color.Gold, Color.Plum];
                var swatch = new Button { Location = new Point(12, 14), Size = new Size(22, 22),
                    FlatStyle = FlatStyle.Flat, BackColor = palette[i % palette.Length], AccessibleName = $"{p.name} 색상 변경" };
                playerColors[id] = swatch.BackColor;
                swatch.Click += (_, _) =>
                {
                    using var picker = new ColorDialog { Color = swatch.BackColor, FullOpen = true };
                    if (picker.ShowDialog(this) != DialogResult.OK) return;
                    playerColors[id] = swatch.BackColor = picker.Color;
                    map.Invalidate();
                };
                number.Visible = false;
                row.Controls.Add(swatch);
            }
            var name = LabelFor(p.name, 10, TextMain, true, new Point(44, 13));
            name.MaximumSize = new Size(132, 22);
            row.Controls.AddRange(new Control[] { number, name, LabelFor(p.faction + "  ·  K/D " + p.score, 8.5f, Muted, false, new Point(44, 40)) });
            list.Controls.Add(row, 0, i);
        }
        panel.Controls.Add(list);
        panel.Controls.Add(LabelFor("플레이어를 선택하면 지도에서 해당 경로만 강조됩니다.", 8.2f, Muted, false, new Point(15, 486)));
        return panel;
    }

    private Control BuildTimeline()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Margin = new Padding(0, 14, 0, 0) };
        panel.Paint += BorderPaint;
        playButton = MakeButton("▶"); playButton.Size = new Size(42, 34); playButton.Location = new Point(16, 16);
        playButton.Click += (_, _) =>
        {
            if (loading || loadedReplay is null) return;
            if (replayTimer.Enabled) StopPlayback();
            else
            {
                if (timelineSlider.Value >= timelineSlider.Maximum) timelineSlider.Value = 0;
                playbackClock.Restart();
                replayTimer.Start();
                playButton.Text = "Ⅱ";
            }
        };
        clock.Location = new Point(70, 25);
        var speed = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 72, Top = 16 };
        double[] speeds = [.5, 1, 2, 4, 8];
        speed.Items.AddRange(speeds.Select(value => $"{value:0.#}×").ToArray());
        speed.SelectedIndex = 1;
        speed.SelectedIndexChanged += (_, _) => playbackSpeed = speeds[speed.SelectedIndex];
        timelineSlider.ValueChanged += (_, _) =>
        {
            if (updatingSlider) return;
            playbackMs = timelineSlider.Value * 1000d;
            if (replayTimer.Enabled) playbackClock.Restart();
            ShowFrame((long)playbackMs);
        };
        panel.Resize += (_, _) =>
        {
            speed.Left = panel.ClientSize.Width - speed.Width - 16;
            timelineSlider.Width = Math.Max(0, speed.Left - timelineSlider.Left - 12);
        };
        panel.Controls.AddRange(new Control[] { playButton!, clock, timelineSlider, speed });
        return panel;
    }

    private void StopPlayback()
    {
        replayTimer.Stop();
        playbackClock.Stop();
        if (playButton is not null) playButton.Text = "▶";
    }

    private static Label Legend(string text, Color color)
    {
        var label = LabelFor("● " + text, 8.5f, color);
        label.Margin = new Padding(0, 0, 18, 0);
        return label;
    }

    private static Button MakeButton(string text)
    {
        var button = new Button { Text = text, Size = new Size(138, 34), FlatStyle = FlatStyle.Flat, BackColor = Raised, ForeColor = TextMain, Font = new Font("Bahnschrift SemiBold", 9f) };
        button.FlatAppearance.BorderColor = Border;
        return button;
    }

    private static Label LabelFor(string text, float size, Color color, bool bold = false, Point? location = null) => new()
    {
        Text = text, AutoSize = true, ForeColor = color, BackColor = Color.Transparent,
        Font = new Font(bold ? "Bahnschrift SemiBold" : "Bahnschrift", size), Location = location ?? Point.Empty
    };

    private static void BorderPaint(object? sender, PaintEventArgs e)
    {
        if (sender is Control c) e.Graphics.DrawRectangle(new Pen(Border), 0, 0, c.Width - 1, c.Height - 1);
    }

    private sealed class ReplayMap : Control
    {
        private Image? mapImage;
        private ReplayMapDefinition? definition;
        private enum UnitKind { Unknown, Infantry, Tank, Artillery, Helicopter, Aircraft }
        public IReadOnlyDictionary<int, int>? UnitCategories;
        public IReadOnlyDictionary<int, string>? UnitNames;
        public IReadOnlyDictionary<int, UnitOption>? UnitOptions;
        private readonly ToolTip loadoutTip = new();
        private readonly List<(RectangleF Bounds, ReplayUnit Unit)> markerHits = [];
        private RectangleF baseMapArea;
        private RectangleF mapArea;
        private ReplayFrame? replayFrame;
        private IReadOnlyDictionary<long, Color>? replayColors;
        private IReadOnlyDictionary<int, Image>? replayImages;
        private IReadOnlyDictionary<long, ReplayPlayer>? replayPlayers;
        private float zoom = 1f;
        private PointF pan;
        private Point dragStart;
        private PointF panStart;
        private bool dragging;

        public ReplayMap()
        {
            DoubleBuffered = true;
            TabStop = true;
            BackColor = Color.FromArgb(35, 39, 34);
            Cursor = Cursors.Hand;
            MouseEnter += (_, _) => Focus();
            MouseWheel += HandleMouseWheel;
            MouseDown += HandleMouseDown;
            MouseMove += HandleMouseMove;
            MouseUp += HandleMouseUp;
            MouseDoubleClick += (_, _) => ResetView();
            Resize += (_, _) => { ClampPan(); Invalidate(); };
        }

        public void SetReplayFrame(ReplayFrame frame, IReadOnlyDictionary<long, ReplayPlayer> players,
            IReadOnlyDictionary<long, Color> colors, IReadOnlyDictionary<int, Image> images)
        {
            replayFrame = frame;
            replayPlayers = players;
            replayColors = colors;
            replayImages = images;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            baseMapArea = FitMapArea(mapImage?.Size ?? new Size(1200, 800));
            mapArea = TransformedMapArea();
            if (mapImage is not null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(mapImage, mapArea);
            }
            using var grid = new Pen(Color.FromArgb(26, 255, 255, 255));
            for (var i = 1; i < 12; i++) g.DrawLine(grid, mapArea.Left + mapArea.Width * i / 12, mapArea.Top, mapArea.Left + mapArea.Width * i / 12, mapArea.Bottom);
            for (var i = 1; i < 8; i++) g.DrawLine(grid, mapArea.Left, mapArea.Top + mapArea.Height * i / 8, mapArea.Right, mapArea.Top + mapArea.Height * i / 8);
            markerHits.Clear();
            if (replayFrame is not null) DrawReplayUnits(g, replayFrame);
            if (definition is not null)
                foreach (var objective in definition.Objectives)
                    DrawObjective(g, objective.U, objective.V, objective.Label[..1]);
            using var hintBackground = new SolidBrush(Color.FromArgb(205, 14, 17, 16));
            g.FillRectangle(hintBackground, 12, 48, 224, 27);
            using var hintText = new SolidBrush(Muted);
            g.DrawString($"휠 확대 · 드래그 이동 · {zoom:0.0}×", new Font("Bahnschrift", 8.5f), hintText, 20, 54);
        }

        private void DrawReplayUnits(Graphics g, ReplayFrame frame)
        {
            foreach (var unit in frame.Units)
            {
                if (definition is null) return;
                var u = (unit.X - definition.West) / definition.Width;
                var v = (definition.North - unit.Z) / definition.Height;
                if (u is < 0 or > 1 || v is < 0 or > 1) continue;
                var point = ToMapPoint(new PointF(u, v));
                markerHits.Add((new RectangleF(point.X - 17, point.Y - 13, 34, 26), unit));
                var replacement = unit.OptionIds.Select(id => UnitOptions?.GetValueOrDefault(id)?.ReplaceUnitName)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
                var team = replayPlayers?.GetValueOrDefault(unit.OwnerId)?.Team ?? 0;
                var color = replayColors?.GetValueOrDefault(unit.OwnerId, team == 1 ? Enemy : Ally) ?? Muted;
                var kind = UnitCategories?.GetValueOrDefault(unit.UnitTypeId) switch
                {
                    1 => UnitKind.Infantry,
                    2 => UnitKind.Tank,
                    3 => UnitKind.Artillery,
                    5 => UnitKind.Helicopter,
                    6 => UnitKind.Aircraft,
                    _ => UnitKind.Unknown
                };
                if (replayImages?.GetValueOrDefault(unit.UnitTypeId) is { } thumbnail)
                {
                    var tile = new RectangleF(point.X - 17, point.Y - 12, 34, 24);
                    using var border = new Pen(color, 2);
                    using var fill = new SolidBrush(Canvas);
                    g.FillRectangle(fill, tile);
                    var scale = Math.Min(32f / thumbnail.Width, 22f / thumbnail.Height);
                    var w = thumbnail.Width * scale;
                    var h = thumbnail.Height * scale;
                    g.DrawImage(thumbnail, point.X - w / 2, point.Y - h / 2, w, h);
                    g.DrawRectangle(border, tile.X, tile.Y, tile.Width, tile.Height);
                }
                else DrawUnitMarker(g, point, kind, string.Empty, color);
                var label = replacement ?? (replayImages?.ContainsKey(unit.UnitTypeId) == true
                    ? null : UnitNames?.GetValueOrDefault(unit.UnitTypeId));
                if (label is null) continue;
                using var text = new SolidBrush(Color.FromArgb(225, TextMain));
                using var background = new SolidBrush(Color.FromArgb(190, Canvas));
                using var labelFont = new Font("Bahnschrift SemiBold", 7f);
                var size = g.MeasureString(label, labelFont);
                g.FillRectangle(background, point.X + 15, point.Y - size.Height / 2, size.Width + 4, size.Height);
                g.DrawString(label, labelFont, text, point.X + 17, point.Y - size.Height / 2);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var unit = e.Button == MouseButtons.None
                ? markerHits.LastOrDefault(marker => marker.Bounds.Contains(e.Location)).Unit : null;
            var tip = string.Empty;
            if (unit is not null)
            {
                var name = UnitNames?.GetValueOrDefault(unit.UnitTypeId) ?? $"Unit #{unit.UnitTypeId}";
                var options = unit.OptionIds.Select(id => UnitOptions?.GetValueOrDefault(id) is { } option
                    ? option.ReplaceUnitName ?? option.Name ?? $"Option #{id}" : $"Option #{id}");
                tip = string.Join(Environment.NewLine, options.Prepend(name));
            }
            if (loadoutTip.GetToolTip(this) != tip) loadoutTip.SetToolTip(this, tip);
        }

        private static void DrawUnitMarker(Graphics g, PointF center, UnitKind kind, string label, Color color)
        {
            const float size = 26;
            var rect = new RectangleF(center.X - size / 2, center.Y - size / 2, size, size);
            using var fill = new SolidBrush(Color.FromArgb(225, 16, 19, 18));
            using var pen = new Pen(color, 2);
            g.FillRectangle(fill, rect);
            g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
            switch (kind)
            {
                case UnitKind.Infantry:
                    g.DrawLine(pen, rect.Left + 5, rect.Top + 5, rect.Right - 5, rect.Bottom - 5);
                    g.DrawLine(pen, rect.Right - 5, rect.Top + 5, rect.Left + 5, rect.Bottom - 5);
                    break;
                case UnitKind.Tank:
                    g.DrawEllipse(pen, rect.Left + 5, rect.Top + 8, 16, 10);
                    g.DrawLine(pen, center.X, center.Y, rect.Right + 7, center.Y - 4);
                    break;
                case UnitKind.Artillery:
                    g.DrawEllipse(pen, center.X - 4, center.Y - 4, 8, 8);
                    g.DrawLine(pen, center.X, center.Y, rect.Right + 8, rect.Top - 3);
                    break;
                case UnitKind.Helicopter:
                    g.DrawEllipse(pen, center.X - 7, center.Y - 5, 14, 10);
                    g.DrawLine(pen, rect.Left + 3, center.Y - 8, rect.Right - 3, center.Y - 8);
                    g.DrawLine(pen, center.X, rect.Top + 2, center.X, center.Y + 5);
                    break;
                case UnitKind.Aircraft:
                    g.DrawLine(pen, center.X, rect.Top + 3, center.X, rect.Bottom - 3);
                    g.DrawLine(pen, rect.Left + 4, center.Y + 2, rect.Right - 4, center.Y - 4);
                    g.DrawLine(pen, center.X, rect.Bottom - 6, rect.Left + 7, rect.Bottom - 2);
                    break;
            }
            if (!string.IsNullOrEmpty(label))
            {
                using var badge = new SolidBrush(color);
                g.FillEllipse(badge, rect.Right - 5, rect.Bottom - 5, 12, 12);
                using var labelBrush = new SolidBrush(Canvas);
                g.DrawString(label, new Font("Bahnschrift SemiBold", 6.5f), labelBrush, rect.Right - 1.8f, rect.Bottom - 3.7f);
            }
        }
        private void DrawObjective(Graphics g, float x, float y, string text)
        { var pt=ToMapPoint(new PointF(x,y)); var px=pt.X; var py=pt.Y; using var b=new SolidBrush(Color.FromArgb(210,20,23,21)); using var p=new Pen(Color.FromArgb(180,TextMain),2); g.FillRectangle(b,px-15,py-15,30,30); g.DrawRectangle(p,px-15,py-15,30,30); g.DrawString(text,new Font("Bahnschrift SemiBold",10),new SolidBrush(TextMain),px-5,py-9); }

        private PointF ToMapPoint(PointF point) => new(mapArea.Left + point.X * mapArea.Width, mapArea.Top + point.Y * mapArea.Height);

        private RectangleF TransformedMapArea()
        {
            var center = new PointF(baseMapArea.Left + baseMapArea.Width / 2 + pan.X, baseMapArea.Top + baseMapArea.Height / 2 + pan.Y);
            var width = baseMapArea.Width * zoom;
            var height = baseMapArea.Height * zoom;
            return new RectangleF(center.X - width / 2, center.Y - height / 2, width, height);
        }

        private void HandleMouseWheel(object? sender, MouseEventArgs e)
        {
            baseMapArea = FitMapArea(mapImage?.Size ?? new Size(1200, 800));
            mapArea = TransformedMapArea();
            var anchor = new PointF((e.X - mapArea.Left) / mapArea.Width, (e.Y - mapArea.Top) / mapArea.Height);
            var oldZoom = zoom;
            zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.2f : 1f / 1.2f), 1f, 6f);
            if (Math.Abs(oldZoom - zoom) < .001f) return;
            mapArea = TransformedMapArea();
            pan.X += e.X - (mapArea.Left + anchor.X * mapArea.Width);
            pan.Y += e.Y - (mapArea.Top + anchor.Y * mapArea.Height);
            ClampPan();
            Invalidate();
        }

        private void HandleMouseDown(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragStart = e.Location;
            panStart = pan;
            Cursor = Cursors.SizeAll;
            Capture = true;
        }

        private void HandleMouseMove(object? sender, MouseEventArgs e)
        {
            if (!dragging) return;
            pan = new PointF(panStart.X + e.X - dragStart.X, panStart.Y + e.Y - dragStart.Y);
            ClampPan();
            Invalidate();
        }

        private void HandleMouseUp(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = false;
            Cursor = Cursors.Hand;
            Capture = false;
        }

        private void ClampPan()
        {
            baseMapArea = FitMapArea(mapImage?.Size ?? new Size(1200, 800));
            var maxX = Math.Max(0, baseMapArea.Width * (zoom - 1) / 2);
            var maxY = Math.Max(0, baseMapArea.Height * (zoom - 1) / 2);
            pan = new PointF(Math.Clamp(pan.X, -maxX, maxX), Math.Clamp(pan.Y, -maxY, maxY));
        }

        private void ResetView()
        {
            zoom = 1f;
            pan = PointF.Empty;
            Invalidate();
        }

        private RectangleF FitMapArea(Size imageSize)
        {
            var available = new RectangleF(0, 38, Width, Math.Max(1, Height - 38));
            var scale = Math.Min(available.Width / imageSize.Width, available.Height / imageSize.Height);
            var width = imageSize.Width * scale;
            var height = imageSize.Height * scale;
            return new RectangleF(available.Left + (available.Width - width) / 2, available.Top + (available.Height - height) / 2, width, height);
        }

        public void SetMap(ReplayMapDefinition map)
        {
            using var stream = ReplayMapCatalog.OpenImage(map) ??
                throw new InvalidDataException($"Map image missing: {map.Name}");
            using var source = new Bitmap(stream);
            var image = new Bitmap(source);
            mapImage?.Dispose();
            mapImage = image;
            definition = map;
            ResetView();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                loadoutTip.Dispose();
                mapImage?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
