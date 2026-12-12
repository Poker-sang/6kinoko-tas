using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KinokoTAS.App.Services;
using KinokoTAS.Core;

namespace KinokoTAS.App;

public partial class MainWindow : Window
{
    public TasProject? Project
    {
        get;
        private set
        {
            field?.Changed -= Refresh;
            field?.LayoutChanged -= OnFrameLayoutChanged;
            field = value;
            field?.Changed += Refresh;
            field?.LayoutChanged += OnFrameLayoutChanged;
            Timeline.Project = value;
            SaveButton.IsEnabled = ExportButton.IsEnabled = value is not null;
            HoldButton.IsEnabled = ReleaseButton.IsEnabled = value?.FrameCount > 0;
        }
    }

    private bool _allowClose;
    private bool _busy;
    private string? _sourcePath;
    private readonly EditorSettingsStore _settings;
    private readonly RecordingWorkspace _workspace;
    private readonly GameInputState _input = new();
    private readonly EditorDialogService _dialogs;
    private readonly GamePreviewPresenter _preview;

    public MainWindow() : this(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppContext.BaseDirectory)
    {
    }

    public MainWindow(string localApplicationData, string workspaceDirectory)
    {
        _settings = new(localApplicationData);
        _workspace = new(workspaceDirectory);
        InitializeComponent();
        _dialogs = new(this);
        _preview = new(GameImage);
        InitializeGamePanel();
        InitializeLibrary();
        InitializeFrameTools();
        ActionPicker.ItemsSource = Replay.Labels;
        Timeline.CellClicked += OnTimelineCellClicked;
        Timeline.FrameActivated += OnTimelineFrameActivated;
        Timeline.BookmarkRequested += OnTimelineBookmarkRequested;
        Timeline.Scrolled += OnTimelineScrolled;
        Closing += OnWindowClosing;
        AddHandler(KeyDownEvent, EditorShortcut, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnDocumentShortcut, RoutingStrategies.Tunnel);
    }
}
