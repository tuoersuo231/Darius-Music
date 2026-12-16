using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CurrentLyrics.Controls;
using CurrentLyrics.Models;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>
/// 频谱设置窗。所有改动都是**实时**的：拖滑块立刻调 <see cref="SpectrumView.RefreshAll"/>，
/// 服务重建缓冲、控件按新参数重画，不用重启。停手 0.7 秒自动写回 data\spectrum.json。
///
/// 1.3.34 起有四级导航（同一个窗口里换页面，不是开新窗）：
/// 全局 → 单独频谱设置（当前播放 + 歌单）→ 歌单内歌曲 → 单曲设置。
/// 全局页和单曲页用的是**同一个** <see cref="SpectrumSettingsPanel"/>，保证两边一模一样。
/// </summary>
public partial class SpectrumSettingsView : UserControl
{
    /// <summary>Close/back requested by the page host's optional 完成 button.</summary>
    public event Action? CloseRequested;

    /// <summary>页面栈里的一页：标题 + 一句说明 + 怎么把自己画出来。</summary>
    private sealed class Page
    {
        public string Title = "";
        public string Subtitle = "";
        /// <summary>global / songs / playlist / song。用来决定"歌单变了要不要重画这一页"。</summary>
        public string Kind = "";
        public Action Build = () => { };
    }

    private readonly Action _onChanged;
    private readonly PlayerController? _player;
    private readonly SpectrumSettingsPanel _panel = new();
    private readonly List<Page> _stack = new();
    private readonly DispatcherTimer _saveGlobal;
    private readonly DispatcherTimer _savePerSong;

    /// <summary>现在面板编辑的是全局那份（否则就是某首歌的快照）。</summary>
    private bool _editingGlobal;

    /// <summary>现在面板编辑的是哪首歌（全局页时是 null）。</summary>
    private Song? _editingSong;

    private int _renderToken;

    public SpectrumSettingsView(Action onChanged, PlayerController? player = null)
    {
        _onChanged = onChanged;
        _player = player;
        InitializeComponent();

        _saveGlobal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _saveGlobal.Tick += (_, _) =>
        {
            _saveGlobal.Stop();
            try { SpectrumOptions.Global.Write(); } catch { }
        };
        _savePerSong = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _savePerSong.Tick += (_, _) =>
        {
            _savePerSong.Stop();
            try { PerSongSpectrumStore.Save(); } catch { }
        };

        _panel.Changed += OnPanelEdited;
        Push(new Page
        {
            Title = "频谱设置",
            Subtitle = "拖滑块立刻生效，不用重启；停手一秒自动存进 data\\spectrum.json。",
            Kind = "global",
            Build = BuildGlobalPage,
        });

        // 歌单在主界面被改过（加歌、删歌、改名）时，这页也要跟着变 —— 否则会出现
        // 「歌单 8 首，这里有 7 行」这种看着像没刷新的情况。
        if (_player != null) _player.PlaylistsChanged += OnPlaylistsChanged;

        Unloaded += (_, _) =>
        {
            if (_player != null) _player.PlaylistsChanged -= OnPlaylistsChanged;
            _saveGlobal.Stop();
            _savePerSong.Stop();
            try { SpectrumOptions.Global.Write(); } catch { }
            try { PerSongSpectrumStore.Save(); } catch { }
        };
    }

    /// <summary>Reveals the page-only 完成 button; the legacy window closes from its title bar.</summary>
    internal void ShowPageCloseButton() => btnPageDone.Visibility = Visibility.Visible;

    private void OnPageDone(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>只重画列表类的页；单曲页正在编辑参数，重画会把面板顶掉。</summary>
    private void OnPlaylistsChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_stack.Count == 0) return;
            if (_stack[^1].Kind is not ("songs" or "playlist")) return;
            Render(toTop: false);
        }), DispatcherPriority.Background);
    }

    // ---------- 页面栈 ----------

    private void Push(Page page)
    {
        _stack.Add(page);
        Render(toTop: true);
    }

    private void Pop()
    {
        if (_stack.Count <= 1) return;
        _stack.RemoveAt(_stack.Count - 1);
        Render(toTop: false);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => Pop();

    /// <summary>重画当前页（改完开关、清掉配置、异步读到标签之后都要重画一次）。</summary>
    private void Refresh()
    {
        Dispatcher.BeginInvoke(new Action(() => Render(toTop: false)), DispatcherPriority.Background);
    }

    private void Render(bool toTop)
    {
        if (_stack.Count == 0) return;
        var page = _stack[^1];
        double keep = toTop ? 0 : scroll.VerticalOffset;
        _renderToken++;

        txtTitle.Text = page.Title;
        txtSubtitle.Text = page.Subtitle;
        txtSubtitle.Visibility = string.IsNullOrWhiteSpace(page.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        btnBack.Visibility = _stack.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (_panel.Parent is Panel parent) parent.Children.Remove(_panel);
        host.Children.Clear();
        _editingGlobal = false;
        _editingSong = null;
        page.Build();
        Dispatcher.BeginInvoke(new Action(() => scroll.ScrollToVerticalOffset(keep)), DispatcherPriority.Loaded);
    }

    /// <summary>把面板挂进当前页并接到某一份参数上。</summary>
    private void AttachPanel(SpectrumSettings target, bool showEnableRow, bool showPlacementRow)
    {
        _panel.Bind(target, showEnableRow, showPlacementRow);
        _panel.IsEnabled = true;
        _panel.Opacity = 1;
        _panel.Margin = new Thickness(0, 12, 0, 0);   // 和上面那张卡片留出间隙，别糊成一块
        if (_panel.Parent is Panel parent) parent.Children.Remove(_panel);
        host.Children.Add(_panel);
    }

    // ---------- ① 全局页 ----------

    private void BuildGlobalPage()
    {
        _editingGlobal = true;
        host.Children.Add(PerSongEntryCard());
        AttachPanel(SpectrumOptions.Global, showEnableRow: true, showPlacementRow: true);
    }

    /// <summary>全局页最上面那张「单独频谱设置」入口卡片。</summary>
    private Border PerSongEntryCard()
    {
        int count = PerSongSpectrumStore.Count;
        int enabled = PerSongSpectrumStore.EnabledCount;

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "单独频谱设置", FontSize = 13 });
        text.Children.Add(CaptionText(new TextBlock
        {
            Text = "给某一首歌单独一套参数，互不影响。",
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        }));

        string right = count == 0
            ? "还没设置 ›"
            : enabled > 0
                ? $"已为 {count} 首歌设置 · {enabled} 首启用 ›"
                : $"已为 {count} 首歌设置 ›";
        var tail = new TextBlock
        {
            Text = right,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        tail.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var grid = new Grid { Margin = new Thickness(18, 14, 16, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(tail, 1);
        grid.Children.Add(tail);

        var card = Card(grid, topMargin: 0);
        Hover(card);
        card.Cursor = Cursors.Hand;
        card.MouseLeftButtonUp += (_, _) => Push(SongListPage());
        return card;
    }

    // ---------- ② 单独频谱设置：当前播放 + 歌单 ----------

    private Page SongListPage() => new()
    {
        Title = "单独频谱设置",
        Subtitle = "每首歌一套自己的参数，开关打开才生效。",
        Kind = "songs",
        Build = BuildSongListPage,
    };

    private void BuildSongListPage()
    {
        var current = _player?.Current;
        var rows = new List<UIElement>();
        if (current != null)
        {
            var entry = PerSongSpectrumStore.Get(current);
            rows.Add(NavRow(Badge(Initial(current.DisplayTitle), current.Cover), "当前播放",
                $"{current.DisplayTitle} · {current.DisplayArtist}",
                enabled: true, () => OpenSongPage(current), highlight: entry?.Enabled == true));
        }
        else
        {
            rows.Add(NavRow(Badge("♪", null), "当前播放", "现在没有在播的歌", enabled: false, click: null));
        }
        host.Children.Add(Card(ListBody(rows), topMargin: 0));

        host.Children.Add(SectionHeader("歌单"));

        var playlists = _player?.Playlists?.ToList() ?? new List<Playlist>();
        if (playlists.Count == 0)
        {
            host.Children.Add(Card(NavRow(Badge("♪", null), "还没有歌单", "先在主界面建一个歌单再来", enabled: false, click: null)));
            return;
        }

        var playlistRows = new List<UIElement>();
        foreach (var playlist in playlists)
        {
            int total = playlist.Songs.Count;
            int cloud = playlist.Songs.Count(Playlist.IsCloud);
            // 本地用 "local:路径"，在线用 "netease:ID" —— 两种键都能查。
            int enabled = playlist.Songs.Count(path =>
                PerSongSpectrumStore.Get(Playlist.IsCloud(path) ? path : PerSongSpectrumStore.KeyFor(path))
                    ?.Enabled == true);
            string info;
            bool usable = total > 0;
            if (!usable)
            {
                info = "空歌单";
            }
            else
            {
                // 首数按**歌单实际条目**算（和主界面列表一致），在线歌曲单独标出来，
                // 否则「歌单 8 首 / 这里 7 首」看起来就像这页没跟着歌单更新。
                info = total + " 首";
                if (cloud > 0) info += $"（{cloud} 首在线）";
                if (enabled > 0) info += $" · {enabled} 首已启用";
            }

            var target = playlist;
            playlistRows.Add(NavRow(
                Badge(Initial(playlist.Name), playlist.CoverImage),
                playlist.Name, info, usable,
                usable ? () => OpenPlaylistPage(target) : null));
        }
        host.Children.Add(Card(ListBody(playlistRows)));
    }

    private void OpenPlaylistPage(Playlist playlist)
    {
        // 副标题里先把首歌数说清楚：歌单里可能有在线歌曲，它们在这页是不能单独设的。
        int cloud = playlist.Songs.Count(Playlist.IsCloud);
        string subtitle = cloud > 0
            ? $"{playlist.Songs.Count} 首 · 其中 {cloud} 首是在线歌曲（暂不支持单独设）"
            : $"{playlist.Songs.Count} 首 · 点一首歌单独调它的频谱参数。";
        Push(new Page
        {
            Title = playlist.Name,
            Subtitle = subtitle,
            Kind = "playlist",
            // 存的可能是旧对象：每次重画都到 _player.Playlists 里重新拿一遍同名/同一个歌单，
            // 这样别处加了歌也立刻能看见。
            Build = () =>
            {
                var live = _player?.Playlists?.FirstOrDefault(p => ReferenceEquals(p, playlist))
                           ?? _player?.Playlists?.FirstOrDefault(p => p.Name == playlist.Name)
                           ?? playlist;
                BuildPlaylistPage(live);
            },
        });
    }

    // ---------- ③ 歌单内 ----------

    private void BuildPlaylistPage(Playlist playlist)
    {
        var local = playlist.Songs.Where(path => !Playlist.IsCloud(path)).ToList();
        var aliveSet = new HashSet<string>(local.Where(Exists), StringComparer.OrdinalIgnoreCase);
        var alive = local.Where(path => aliveSet.Contains(path)).ToList();
        var rows = new List<UIElement>();
        var tagTargets = new List<(Song Song, TextBlock Title, TextBlock Sub)>();
        int cloudCount = 0;

        // **按歌单原本的顺序**走，在线歌曲也占一行，而且和本地歌曲一样可以单独设：
        // 单曲配置是按 Song.Key 存的（本地 "local:路径"，在线 "netease:ID"），在线歌的键
        // 早就存在存档里了，跟播放时用的也是同一套（SpectrumOptions.Resolve → 按首歌配置）。
        // 以前这里直接过滤掉在线条目：歌单 8 首、页面上只有 7 行，看起来就像这页没跟着歌单更新。
        foreach (var path in playlist.Songs)
        {
            if (Playlist.IsCloud(path))
            {
                cloudCount++;
                var entry = PerSongSpectrumStore.Get(path);      // "netease:ID" 本身就是键
                var song = CloudSong(path, entry);
                var (row, _, subBlock) = SongRow(song, entry);
                subBlock.Text = string.IsNullOrWhiteSpace(song.Artist)
                    ? "在线歌曲"
                    : song.Artist + " · 在线歌曲";
                rows.Add(row);
                continue;
            }
            if (!aliveSet.Contains(path)) continue;      // 文件不在了：另外列在下面的「失效歌曲」里
            var localEntry = PerSongSpectrumStore.Get(PerSongSpectrumStore.KeyFor(path));
            var localSong = Shell(path, localEntry);
            var (localRow, titleBlock, localSub) = SongRow(localSong, localEntry);
            rows.Add(localRow);
            tagTargets.Add((localSong, titleBlock, localSub));
        }

        if (rows.Count == 0)
        {
            host.Children.Add(Card(NavRow(Badge("♪", null), "这个歌单还没有歌", "先往歌单里加几首歌再来",
                enabled: false, click: null), topMargin: 0));
        }
        else
        {
            host.Children.Add(Card(ListBody(rows), topMargin: 0));
            if (cloudCount > 0)
            {
                host.Children.Add(SectionHeader(
                    $"共 {rows.Count} 首 · 其中 {cloudCount} 首是在线歌曲（配置按「在线 ID」存，换歌单也认得）"));
            }
        }

        // 失效歌曲：每歌单最多列 10 条，留在最底下单独一段；删歌不会顺手删配置。
        var missing = new List<(string Path, PerSongSpectrum Entry)>();
        foreach (var path in local)
        {
            if (alive.Contains(path)) continue;
            var entry = PerSongSpectrumStore.Get(PerSongSpectrumStore.KeyFor(path));
            if (entry != null) missing.Add((path, entry));
        }
        if (missing.Count > 0)
        {
            host.Children.Add(SectionHeader($"失效歌曲 · 最多 {PerSongSpectrumStore.MissingPerPlaylist} 条"));
            var dead = new List<UIElement>();
            foreach (var (path, entry) in missing.Take(PerSongSpectrumStore.MissingPerPlaylist))
            {
                var song = Shell(path, entry);
                dead.Add(NavRow(Badge(Initial(song.DisplayTitle), null), song.DisplayTitle, "文件不存在",
                    enabled: true, () => OpenSongPage(song), muted: true));
            }
            host.Children.Add(Card(ListBody(dead)));
            if (missing.Count > PerSongSpectrumStore.MissingPerPlaylist)
            {
                host.Children.Add(SectionHeader(
                    $"还有 {missing.Count - PerSongSpectrumStore.MissingPerPlaylist} 条没有列出来"));
            }
        }

        FillTags(tagTargets, _renderToken);
    }

    private static bool Exists(string path)
    {
        try { return File.Exists(path); } catch { return false; }
    }

    /// <summary>在线歌曲：歌单里只存 "netease:ID"。能对上当前视图 / 正在播放的那首就借它的
    /// 歌名、歌手（还能带封面），对不上就用存档里的名字，再不行显 ID —— 总之这一行得在。</summary>
    private Song CloudSong(string path, PerSongSpectrum? entry)
    {
        long id = Playlist.CloudId(path);
        var live = FindLive(path);
        if (live != null) return live;
        return new Song
        {
            Source = SongSource.Netease,
            Path = path,
            NeteaseId = id,
            Title = entry?.Name is { Length: > 0 } name
                ? name
                : (id > 0 ? $"网易云 #{id}" : "在线歌曲"),
            Artist = entry?.Artist ?? "",
        };
    }

    private Song? FindLive(string key)
    {
        var current = _player?.Current;
        if (current != null && string.Equals(current.Key, key, StringComparison.OrdinalIgnoreCase))
            return current;
        var list = _player?.Songs;
        if (list != null)
        {
            foreach (var song in list)
            {
                if (string.Equals(song.Key, key, StringComparison.OrdinalIgnoreCase)) return song;
            }
        }
        return null;
    }

    /// <summary>没有标签（或者文件已经不在）时用的"壳"：歌名歌手来自存档，路径决定 Key。</summary>
    private static Song Shell(string path, PerSongSpectrum? entry) => new()
    {
        Source = SongSource.Local,
        Path = path,
        Title = entry?.Name ?? "",
        Artist = entry?.Artist ?? "",
    };

    /// <summary>
    /// 歌单里只存了路径，歌名歌手得读标签。标签有缓存，通常瞬间就回来；
    /// 这里放后台读、读到再把两行字换掉，不阻塞页面。
    /// 注意：**不能用 await 回 UI 线程** —— QA 的离屏泵里 SynchronizationContext 可能是空的，
    /// 续体会掉到线程池上，改 TextBlock 直接炸「另一个线程拥有该对象」。统一用 Dispatcher。
    /// </summary>
    private void FillTags(List<(Song Song, TextBlock Title, TextBlock Sub)> items, int token)
    {
        if (items.Count == 0) return;
        Task.Run(() => items.Select(item =>
        {
            try
            {
                var song = TagReader.Read(item.Song.Path);
                return (song.DisplayTitle, song.DisplayArtist);
            }
            catch { return ("", ""); }
        }).ToArray()).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully) return;
            var metas = task.Result;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (token != _renderToken) return;
                for (int i = 0; i < items.Count && i < metas.Length; i++)
                {
                    var (title, artist) = metas[i];
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    items[i].Song.Title = title;
                    items[i].Song.Artist = artist;
                    items[i].Title.Text = title;
                    items[i].Sub.Text = artist;
                }
            }), DispatcherPriority.Background);
        });
    }

    // ---------- ④ 单曲设置 ----------

    private void OpenSongPage(Song song)
    {
        Push(new Page
        {
            Title = song.DisplayTitle,
            Subtitle = song.Artist,
            Build = () => BuildSongPage(song),
        });
    }

    private void BuildSongPage(Song song)
    {
        _editingSong = song;
        var entry = PerSongSpectrumStore.Get(song);
        bool on = entry?.Enabled == true;

        var body = new StackPanel();
        var switchRow = new Grid();
        var label = new TextBlock { Text = "启用这首的频谱", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = on,
        };
        toggle.Click += (_, _) => SetSongEnabled(song, toggle.IsChecked == true);
        switchRow.Children.Add(label);
        switchRow.Children.Add(toggle);
        body.Children.Add(switchRow);

        var hint = CaptionText(new TextBlock
        {
            Text = on
                ? "这首歌用自己这套参数；播它的时候全局那些滑块不生效。"
                : entry == null
                    ? "现在跟随全局设置。打开开关会以此刻的全局参数为起点，之后全局再改也不影响这首。"
                    : "配置留着没删，关着的时候就跟着全局走；再打开就恢复下面这套。",
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(hint);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var copy = Ghost("复制全局设置");
        copy.IsEnabled = on;
        copy.Click += (_, _) => CopyGlobalToSong(song);
        var clear = Ghost("清除这首的配置");
        clear.IsEnabled = on;
        clear.Click += (_, _) => ClearSong(song);
        buttons.Children.Add(copy);
        buttons.Children.Add(clear);
        body.Children.Add(buttons);

        host.Children.Add(Card(body, topMargin: 0, padding: 18));

        AttachPanel(entry?.Settings ?? SpectrumOptions.Resolve(song).Clone(),
            showEnableRow: false, showPlacementRow: false);
        _panel.IsEnabled = on;
        _panel.Opacity = on ? 1 : 0.5;
    }

    /// <summary>这首歌的开关（歌单行和单曲页共用一套逻辑）。</summary>
    private void SetSongEnabled(Song song, bool on)
    {
        var entry = PerSongSpectrumStore.Get(song);
        if (on)
        {
            entry ??= PerSongSpectrumStore.Ensure(song);
            entry.Enabled = true;
            if (string.IsNullOrWhiteSpace(entry.Name)) entry.Name = song.DisplayTitle;
            if (string.IsNullOrWhiteSpace(entry.Artist)) entry.Artist = song.Artist;
        }
        else if (entry != null)
        {
            entry.Enabled = false;
        }
        if (entry != null) PerSongSpectrumStore.Touch(entry);
        PerSongSpectrumStore.Save();
        ApplyEffective(song);
        Refresh();
    }

    private void CopyGlobalToSong(Song song)
    {
        var entry = PerSongSpectrumStore.Get(song);
        if (entry == null) return;
        entry.Settings = SpectrumOptions.Global.Clone();
        entry.Settings.Enabled = false;
        PerSongSpectrumStore.Touch(entry);
        PerSongSpectrumStore.Save();
        ApplyEffective(song);
        Refresh();
    }

    private void ClearSong(Song song)
    {
        PerSongSpectrumStore.Remove(song);
        PerSongSpectrumStore.Save();
        ApplyEffective(song);
        Refresh();
    }

    /// <summary>改完某首歌之后：如果它正在播，立刻换参数重画（别的歌不动）。</summary>
    private void ApplyEffective(Song? song)
    {
        if (song != null && _player?.Current != null &&
            string.Equals(_player.Current.Key, song.Key, StringComparison.OrdinalIgnoreCase))
        {
            SpectrumOptions.ApplyFor(song);
        }
        SpectrumView.RefreshAll();
    }

    // ---------- 面板改动 ----------

    private void OnPanelEdited(bool placement)
    {
        if (_editingGlobal)
        {
            SpectrumView.RefreshAll();
            // 只有动了"面板透出"才需要重排窗口配色（面板透明度跟着层走），拖条不用。
            if (placement) _onChanged?.Invoke();
            _saveGlobal.Stop();
            _saveGlobal.Start();
            return;
        }

        var song = _editingSong;
        if (song == null) return;
        if (PerSongSpectrumStore.Get(song) is { } entry) PerSongSpectrumStore.Touch(entry);
        ApplyEffective(song);
        _savePerSong.Stop();
        _savePerSong.Start();
        // 「最近用过的颜色」存在全局那份里，所以那边也要写。
        _saveGlobal.Stop();
        _saveGlobal.Start();
    }

    // ---------- 行 / 卡片的构造 ----------

    private Border Card(UIElement child, double topMargin = 12, double padding = 0)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(padding),
            Margin = new Thickness(0, topMargin, 0, 0),
            Child = child,
            Background = Brushes.Transparent,
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");
        return border;
    }

    /// <summary>把若干行塞进一张卡片，行之间画 1 px 分隔线。</summary>
    private StackPanel ListBody(IEnumerable<UIElement> rows)
    {
        var stack = new StackPanel();
        bool first = true;
        foreach (var row in rows)
        {
            if (!first)
            {
                var line = new Border { Height = 1, Margin = new Thickness(14, 0, 14, 0) };
                line.SetResourceReference(Border.BackgroundProperty, "HairlineBrush");
                stack.Children.Add(line);
            }
            stack.Children.Add(row);
            first = false;
        }
        return stack;
    }

    private TextBlock SectionHeader(string text)
    {
        var block = new TextBlock { Text = text, Margin = new Thickness(6, 18, 0, 8) };
        block.SetResourceReference(StyleProperty, "Caption");
        return block;
    }

    /// <summary>可以点进去的一行：[图标] 标题 / 说明 [›]。</summary>
    private Border NavRow(UIElement badge, string title, string subtitle, bool enabled, Action? click,
        bool highlight = false, bool muted = false)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (highlight) titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var subBlock = CaptionText(new TextBlock
        {
            Text = subtitle,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(titleBlock);
        if (!string.IsNullOrWhiteSpace(subtitle)) text.Children.Add(subBlock);

        var grid = new Grid { Margin = new Thickness(14, 11, 14, 11), Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(badge);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var chevron = new TextBlock
        {
            Text = "›",
            FontSize = 15,
            Opacity = 0.45,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(chevron);

        var card = new Border { Child = grid, Background = Brushes.Transparent };
        if (enabled && click != null)
        {
            card.Cursor = Cursors.Hand;
            Hover(card);
            card.MouseLeftButtonUp += (_, _) => click();
        }
        else
        {
            card.Opacity = muted ? 0.55 : 0.45;
            chevron.Visibility = Visibility.Collapsed;
        }
        return card;
    }

    /// <summary>歌单里的一行：[图标] 歌名 / 歌手 [开关]。点字进单曲页，点开关直接开/关。</summary>
    private (Border Row, TextBlock Title, TextBlock Sub) SongRow(Song song, PerSongSpectrum? entry)
    {
        var titleBlock = new TextBlock
        {
            Text = song.DisplayTitle,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var subBlock = CaptionText(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(song.Artist) ? "未知歌手" : song.Artist,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleBlock);
        text.Children.Add(subBlock);

        var toggle = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = entry?.Enabled == true,
            Margin = new Thickness(10, 0, 0, 0),
        };
        toggle.Click += (_, _) => SetSongEnabled(song, toggle.IsChecked == true);

        var grid = new Grid { Margin = new Thickness(14, 11, 14, 11), Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Badge(Initial(song.DisplayTitle), null));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(toggle, 2);
        grid.Children.Add(toggle);

        var row = new Border { Child = grid, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        Hover(row);
        row.MouseLeftButtonUp += (_, _) => OpenSongPage(song);
        return (row, titleBlock, subBlock);
    }

    private static TextBlock CaptionText(TextBlock block)
    {
        block.SetResourceReference(FrameworkElement.StyleProperty, "Caption");
        return block;
    }

    private static Border Badge(string initial, BitmapSource? cover)
    {
        var border = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x2E, 0x4C, 0x8D, 0xFF)),
        };
        if (cover != null)
        {
            try
            {
                border.Background = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
                return border;
            }
            catch { }
        }
        border.Child = new TextBlock
        {
            Text = initial,
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.95,
        };
        return border;
    }

    private static string Initial(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return "♪";
        return char.IsSurrogatePair(text, 0) ? text[..2] : text[..1];
    }

    private Button Ghost(string text)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(12, 4, 12, 4),
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0),
        };
        return button;
    }

    private static void Hover(Border card)
    {
        var hot = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        hot.Freeze();
        card.MouseEnter += (_, _) => card.Background = hot;
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
    }

    // ---------- QA ----------

    /// <summary>QA：滚到最底部（截图验证下面几张卡片）。</summary>
    internal string DebugScrollEnd()
    {
        scroll.ScrollToEnd();
        return $"offset={scroll.VerticalOffset:0}/{scroll.ScrollableHeight:0}";
    }

    /// <summary>QA：滚到中段（面板透出那一组就在这儿）。</summary>
    internal string DebugScrollMid()
    {
        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * 0.55);
        return $"offset={scroll.VerticalOffset:0}/{scroll.ScrollableHeight:0}";
    }

    /// <summary>QA：像拖滑块一样改一次「颜色暗度」，走和用户完全相同的回调链。</summary>
    internal string DebugSetDarkness(double value) => _panel.DebugSetDarkness(value);

    internal string DebugSetHeight(double value) => _panel.DebugSetHeight(value);

    internal string DebugSetSeeThrough(int value) => _panel.DebugSetSeeThrough(value);

    internal string DebugPickColor(string hex) => _panel.DebugPickColor(hex);

    internal string DebugOpenPicker() => _panel.DebugOpenPicker();

    internal string DebugShowColorCard() => _panel.DebugShowColorCard();

    /// <summary>QA：报当前参数。</summary>
    internal string DebugState() => _panel.DebugState();

    /// <summary>QA：报告当前自动判断出来的层级（1.3.16 起没有开关了）。</summary>
    internal string DebugLayer() =>
        $"layer={(SpectrumOptions.Backdrop ? "backdrop" : "overlay")} see={SpectrumOptions.Global.PanelSeeThrough}";

    /// <summary>QA：进「单独频谱设置」页，再进第一个歌单，报每首歌的开关状态。</summary>
    internal string DebugOpenSongList()
    {
        Push(SongListPage());
        return $"playlists={_player?.Playlists?.Count ?? 0} current={_player?.Current?.DisplayTitle ?? "-"}";
    }

    /// <summary>QA：进第一个歌手单，返回路径 + 是否开了单曲设置。</summary>
    internal string DebugOpenFirstPlaylist()
    {
        var playlist = _player?.Playlists?.FirstOrDefault();
        if (playlist == null) return "no-playlist";
        Push(SongListPage());
        OpenPlaylistPage(playlist);
        var local = playlist.Songs.Where(path => !Playlist.IsCloud(path)).ToList();
        return $"playlist={playlist.Name} songs={local.Count} " +
               $"enabled={local.Count(p => PerSongSpectrumStore.Get(PerSongSpectrumStore.KeyFor(p))?.Enabled == true)}";
    }

    /// <summary>QA：报当前页面栈 + 面板接的是哪一份（验证"改完开关重画"真的发生了）。</summary>
    internal string DebugPageState() =>
        $"pages={_stack.Count} title={txtTitle.Text} panelEnabled={_panel.IsEnabled} " +
        $"targetBars={_panel.Target.Bars} targetEnabled={_panel.Target.Enabled} " +
        $"editing={(_editingGlobal ? "global" : _editingSong?.DisplayTitle ?? "-")}";

    /// <summary>QA：进第一个歌单里第 n 首的单曲设置页。</summary>
    internal string DebugOpenSongPage(int index)
    {
        var playlist = _player?.Playlists?.FirstOrDefault();
        var local = playlist?.Songs.Where(path => !Playlist.IsCloud(path)).ToList() ?? new List<string>();
        if (index < 0 || index >= local.Count) return "no-song";
        var song = Shell(local[index], PerSongSpectrumStore.Get(PerSongSpectrumStore.KeyFor(local[index])));
        OpenSongPage(song);
        var entry = PerSongSpectrumStore.Get(song);
        return $"song={song.DisplayTitle} entry={(entry == null ? "none" : entry.Enabled ? "on" : "off")} " +
               $"panelEnabled={_panel.IsEnabled} bars={_panel.Target.Bars}";
    }

    /// <summary>QA：把第 n 首本地歌的单独设置打开（等同点那行的开关），返回它生效后的参数。</summary>
    internal string DebugToggleSong(int index, bool on)
    {
        var playlist = _player?.Playlists?.FirstOrDefault();
        var local = playlist?.Songs.Where(path => !Playlist.IsCloud(path)).ToList() ?? new List<string>();
        if (index < 0 || index >= local.Count) return "no-song";
        var song = Shell(local[index], PerSongSpectrumStore.Get(PerSongSpectrumStore.KeyFor(local[index])));
        SetSongEnabled(song, on);
        var entry = PerSongSpectrumStore.Get(song);
        var live = SpectrumOptions.Resolve(song);
        return $"song={song.DisplayTitle} entry={entry?.Enabled} live={live.Enabled} " +
               $"bars={live.Bars} height={live.Height:0} color={live.Color} " +
               $"globalBars={SpectrumOptions.Global.Bars} count={PerSongSpectrumStore.Count}";
    }
}
