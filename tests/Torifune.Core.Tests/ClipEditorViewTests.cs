using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;
using Torifune.Core.Services.VideoManagement;
using Torifune.Desktop;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

[Collection("Torifune desktop")]
public sealed class ClipEditorViewTests(DesktopTestApplication app)
{
    [ClipDesktopFact]
    public Task 区間編集タブで管理動画を選びプレビューの現在位置から指定した区間を保存する() => app.RunAsync(async () =>
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await VideoClipTests.CreateVideoAsync(env, audio: false);
        var other = Path.Combine(env.Source, "別の動画.mkv");
        File.Copy(source, other);
        var videos = new ObservableCollection<ManagedVideoItemViewModel> { Item(other), Item(source) };
        LibVLCSharp.Shared.Core.Initialize();
        using var vlc = new LibVLC("--quiet");
        var service = VideoClipTests.Service(env);
        string? exported = null;
        var view = new ClipEditorView
        {
            Vlc = vlc,
            VideoSearch = new(videos),
            EditorFactory = path =>
            {
                var editor = new ClipEditorViewModel(service, path);
                editor.Exported += (_, output) => exported = output;
                return editor;
            },
        };
        var editorTab = new TabItem { Header = "区間編集", Content = view };
        var tabs = new TabControl { Items = { new TabItem { Header = "完了", Content = new TextBlock() }, editorTab } };
        var window = new Window { Width = 900, Height = 600, Content = tabs };
        try
        {
            window.Show();
            tabs.SelectedItem = editorTab;
            var list = view.FindControl<ListBox>("VideoList")!;
            list.SelectedItem = videos[1];
            var vm = Assert.IsType<ClipEditorViewModel>(view.DataContext);
            Assert.Equal(source, vm.SourcePath);
            var slider = view.FindControl<Slider>("SeekBar")!;
            var controls = view.FindControl<StackPanel>("PlaybackControls")!;
            var video = view.FindControl<LibVLCSharp.Avalonia.VideoView>("Video")!;
            // The tab content is attached on the next layout pass, which creates the player.
            await UntilAsync(() => video.MediaPlayer is not null);
            var player = video.MediaPlayer!;
            await UntilAsync(() => controls.IsEffectivelyEnabled && player.State == VLCState.Paused);
            slider.Value = 1;
            await UntilAsync(() => player.Time is >= 1000 and < 1100);
            view.FindControl<Button>("MarkStart")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("00:00:01", vm.StartTimeText);
            slider.Value = 2;
            await UntilAsync(() => player.Time is >= 2000 and < 2100);
            view.FindControl<Button>("MarkEnd")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("00:00:02", vm.EndTimeText);
            var export = view.FindControl<Button>("SaveClip")!;
            Assert.Same(vm.ExportCommand, export.Command);
            var exporting = vm.ExportCommand.ExecuteAsync(null);
            Assert.False(list.IsEffectivelyEnabled);
            view.Open(other);
            Assert.Same(vm, view.DataContext);
            Assert.Contains("書き出し中", vm.Message);
            await exporting;
            var clip = Path.Combine(env.Source, "区間 テスト.clip.mp4");
            Assert.True(File.Exists(clip), vm.Message);
            Assert.Equal(clip, exported);
            Assert.True(list.IsEffectivelyEnabled);
            // The host inserts the clip into the shared list; the edited source must stay selected.
            videos.Insert(1, Item(clip));
            Assert.Same(videos[2], list.SelectedItem);
            Assert.Same(vm, view.DataContext);

            var play = view.FindControl<Button>("PlayPause")!;
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => player.State == VLCState.Ended);
            slider.Value = 1.5;
            // Pressing play before the restarted media opens must still honour the seek.
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("一時停止", play.Content);
            await UntilAsync(() => player.State == VLCState.Playing && player.Time is >= 1500 and < 2500 &&
                Equals(play.Content, "一時停止"));
            await UntilAsync(() => player.State == VLCState.Ended);
            slider.Value = 1.5;
            await UntilAsync(() => player.State == VLCState.Paused && player.Time is >= 1500 and < 1600);

            tabs.SelectedIndex = 0;
            await UntilAsync(() => video.MediaPlayer is null && player.State is VLCState.Stopped or VLCState.NothingSpecial);
            tabs.SelectedItem = editorTab;
            await UntilAsync(() => ReferenceEquals(video.MediaPlayer, player) && controls.IsEffectivelyEnabled &&
                player.State == VLCState.Paused && player.Time is >= 1500 and < 1600);
            Assert.Same(vm, view.DataContext);

            // Hiding during batch processing keeps the view attached, so it must release the file itself.
            view.IsVisible = false;
            await UntilAsync(() => video.MediaPlayer is null && player.State is VLCState.Stopped or VLCState.NothingSpecial);
            view.IsVisible = true;
            await UntilAsync(() => ReferenceEquals(video.MediaPlayer, player) && controls.IsEffectivelyEnabled &&
                player.State == VLCState.Paused && player.Time is >= 1500 and < 1600);
        }
        finally
        {
            window.Close();
            view.ReleasePlayer();
        }
    });

    [DesktopFact]
    public Task 管理動画の一覧を切り替えても動画ごとの入力を保持し一覧の再読込で選択を解除する() => app.RunAsync(async () =>
    {
        await using var env = new TransferTestEnvironment();
        var first = env.SourceFile("a.mp4");
        var second = env.SourceFile("b.mp4");
        var videos = new ObservableCollection<ManagedVideoItemViewModel> { Item(first), Item(second) };
        var service = VideoClipTests.Service(env);
        var search = new VideoListSearchViewModel(videos);
        var view = new ClipEditorView { EditorFactory = path => new ClipEditorViewModel(service, path), VideoSearch = search };
        var window = new Window { Width = 900, Height = 600, Content = view };
        try
        {
            window.Show();
            var list = view.FindControl<ListBox>("VideoList")!;
            var emptyEditor = view.FindControl<TextBlock>("EmptyState")!;
            Assert.True(list.IsVisible);
            Assert.True(emptyEditor.IsVisible);
            list.SelectedItem = videos[0];
            var firstEditor = Assert.IsType<ClipEditorViewModel>(view.DataContext);
            Assert.False(emptyEditor.IsVisible);
            firstEditor.StartTimeText = "00:00:05";
            list.SelectedItem = videos[1];
            Assert.Equal(second, Assert.IsType<ClipEditorViewModel>(view.DataContext).SourcePath);
            view.Open(first);
            Assert.Same(firstEditor, view.DataContext);
            Assert.Same(videos[0], list.SelectedItem);
            Assert.Equal("00:00:05", firstEditor.StartTimeText);

            search.SearchText = "b.";
            Assert.Same(videos[1], Assert.Single(list.Items));
            Assert.Null(list.SelectedItem);
            Assert.Same(firstEditor, view.DataContext);
            search.SearchText = "missing";
            Assert.True(view.FindControl<TextBlock>("SearchEmptyState")!.IsVisible);
            Assert.False(view.FindControl<TextBlock>("ListEmptyState")!.IsVisible);
            search.SearchText = "";
            Assert.Same(videos[0], list.SelectedItem);
            Assert.Same(firstEditor, view.DataContext);
            Assert.Equal("00:00:05", firstEditor.StartTimeText);

            videos.Clear();
            Assert.Null(view.DataContext);
            Assert.False(list.IsVisible);
            Assert.True(view.FindControl<TextBlock>("ListEmptyState")!.IsVisible);
            Assert.True(emptyEditor.IsVisible);
            videos.Add(Item(first));
            list.SelectedItem = videos[0];
            Assert.NotSame(firstEditor, view.DataContext);
        }
        finally
        {
            window.Close();
            view.ReleasePlayer();
        }
    });

    [DesktopFact]
    public Task 両タブの検索欄は入力ごとに独立して一覧を絞り込む() => app.RunAsync(async () =>
    {
        var vm = DependencyConsentTests.CreateVideoListTestViewModel("東京旅行.MP4", "東旅.mkv", "旅の東.mp4");
        await vm.LoadVideoManagementDirectoryCommand.ExecuteAsync("videos");
        var window = new MainWindow();
        try
        {
            window.Show();
            vm.IsReady = true;
            window.DataContext = vm;
            var tabs = window.FindControl<TabControl>("QueueTabs")!;
            var management = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "動画管理"));
            tabs.SelectedItem = management;
            TextBox? SearchBox(VideoListSearchViewModel search) =>
                window.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(box => box.DataContext == search);
            await UntilAsync(() => SearchBox(vm.ManagedVideoSearch) is not null);
            var input = SearchBox(vm.ManagedVideoSearch)!;
            var managed = window.FindControl<ListBox>("ManagedVideoList")!;
            input.Focus();
            input.Text = "東";
            Assert.Equal(3, managed.ItemCount);
            input.Text = "東旅";
            Assert.Same(vm.ManagedVideos[1], Assert.Single(managed.Items));
            window.GetVisualDescendants().OfType<CheckBox>().Single(box => box.DataContext == vm.ManagedVideoSearch).IsChecked = true;
            Assert.Equal(vm.ManagedVideos.Take(2), managed.Items.Cast<ManagedVideoItemViewModel>());

            tabs.SelectedItem = window.FindControl<TabItem>("ClipEditorTab");
            await UntilAsync(() => SearchBox(vm.ClipVideoSearch) is not null);
            var clipList = window.FindControl<ClipEditorView>("ClipEditor")!.FindControl<ListBox>("VideoList")!;
            Assert.Equal(3, clipList.ItemCount);
            var clipInput = SearchBox(vm.ClipVideoSearch)!;
            clipInput.Text = ".mp4";
            Assert.Equal(new[] { vm.ManagedVideos[0], vm.ManagedVideos[2] }, clipList.Items.Cast<ManagedVideoItemViewModel>());
            clipInput.Text = "東旅";
            Assert.Same(vm.ManagedVideos[1], Assert.Single(clipList.Items));
            tabs.SelectedItem = management;
            await UntilAsync(() => SearchBox(vm.ManagedVideoSearch) is not null);
            Assert.Equal("東旅", SearchBox(vm.ManagedVideoSearch)!.Text);
            Assert.Equal(2, managed.ItemCount);
            SearchBox(vm.ManagedVideoSearch)!.Text = "";
            Assert.Equal(3, managed.ItemCount);
        }
        finally
        {
            window.Close();
        }
    });

    private static ManagedVideoItemViewModel Item(string path) =>
        new(new ManagedVideoFile(path, Path.GetFileName(path), new FileInfo(path).Length));

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready())
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class ClipDesktopFactAttribute : FactAttribute
    {
        public ClipDesktopFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("TORIFUNE_TEST_DESKTOP") != "1" ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY")))
            {
                Skip = "WindowsでTORIFUNE_TEST_DESKTOP=1とTORIFUNE_TEST_FFMPEG_DIRECTORYを指定してください。";
            }
        }
    }
}
