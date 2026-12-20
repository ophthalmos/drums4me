using Drums4me.Classes;
using Drums4me.Controls;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Drums4me.Forms;

public partial class FrmDrums4me : Form, IMessageFilter
{
    private const int MaxRestartTries = 5;
    private const int MaxDeviceLosses = 3;
    private const double DeviceLossWindowSeconds = 30;
    private const int BarFlashMs = 120;
    private const int TempoStep = 1;
    private const int TempoBigStep = 5;
    private const int VolumeStep = 5;
    private const int TrainerDefaultRange = 20;
    private static string RenameCaption => Lng.T("&Umbenennen…");
    private static string RenameLockedCaption => Lng.T("Umbenennen (nur bei eigenen Kits)");
    private static string CountInCaption => Lng.T("Vorzählen");
    private static string SequenceError => Lng.T("Abfolge: Erlaubt sind die Ziffern 0 bis 4 und Wiederholungen wie 1x8.");
    private const int WmMouseMove = 0x0200;
    private const int WmMouseLeave = 0x02A3;
    private const int MaxKitChecks = 40;   // bei zwei je Sekunde also 20 Sekunden

    private static readonly string DefaultProjectFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), AppSettings.AppName);
    private static readonly string KitFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppSettings.AppName, "Kits");

    // Hierhin installieren die Kit-Pakete und das Setup die Vorlagen. Für normale Benutzer sind diese Dateien schreibgeschützt.
    private static readonly string SharedFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppSettings.AppName);
    private static readonly string SharedKitFolder = Path.Combine(SharedFolder, "Kits");

    // Ein Ordner für alle Vorlagen, installierte wie eigene. Neue Dateien darf dort jeder Benutzer anlegen,
    // ändern und löschen nur die eigenen; installierte gehören den Administratoren.
    private static readonly string SharedTemplateFolder = Path.Combine(SharedFolder, "Vorlagen");

    private readonly SequencerEngine _engine;
    private readonly AppSettings _settings = AppSettings.Load();
    private List<DrumKit> _kits = [];
    private List<DrumKit>? _changedKits;   // der beim vorigen Nachsehen gefundene, noch nicht übernommene Stand
    private int _kitChecks;
    private DrumKit _kit = DrumKit.Empty;
    private string? _substituteKit;   // klingt, solange das Kit des Projekts fehlt
    private Project _project = Project.CreateDefault();
    private WasapiPlayer? _output;
    private string? _filePath;
    private bool _dirty;
    private Project _savedProject;
    private bool _fromTemplate;   // das Projekt begann als Kopie einer Vorlage
    private readonly UndoHistory _history;
    private bool _updatingUi;
    private bool _sequenceActive;
    private const int MaxStatusPathLength = 60;
    private const int RibbonPagePadding = 4;
    private const int TrailingSpace = 12;   // so viel freier Platz muss hinter dem letzten Trenner bleiben
    private const string TapSign = "♩ = ?";   // schmale Leerzeichen, damit die Zeile bei gleicher Breite größer sein kann
    private const string TapWord = "Tap";
    private const float TapSignScale = 1.5f;   // so viel größer als das Wort darunter
    private const int TabMarkerHeight = 3;
    private const int TabMarkerInset = 3;
    private static string AllFilterItems => Lng.T("Alle");
    private const string PlaySymbol = "▶";
    private const string StopSymbol = "■";

    private string _projectFolder = DefaultProjectFolder;
    private string? _otherFolder;
    private bool _fillingFilters;
    private readonly string? _startFile;
    private string? _pendingFile;
    private long _flashedBar = -1;
    private long _flashEnd;
    private int _trainerBpm;
    private WasapiPlayer? _previewOutput;
    private MMDevice? _outputDevice;
    private MMDevice? _previewDevice;
    private const int EmptyStepHintMs = 6000;   // so lange bleibt der Hinweis nach einem Rechtsklick auf einen leeren Schritt stehen

    private int _menuTrack;
    private int _menuPattern;
    private int _menuBeat;

    // Was zuletzt kopiert wurde: ein PatternClip oder ein BeatClip. Die Ablage gilt nur im Programm.
    private object? _clip;
    private int _dragPattern = -1;   // das Pattern, dessen Knopf gerade gezogen wird
    private Point _dragPatternStart;
    private bool _draggingPattern;
    private long _playStart;
    private int _restartTries;
    private int _deviceLosses;
    private long _firstDeviceLoss;
    private string? _deviceLossMessage;
    private Size _defaultSize;
    private string? _hoverHint;
    private string? _statusError;
    private string? _notice;
    private readonly SystemColorMode _startColorMode;   // die Darstellung, mit der das Programm gestartet ist

    /// <summary>Nach dem Schließen startet Program das Programm neu (nach einem Wechsel von Sprache oder Darstellung).</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>Die Projektdatei, die beim Schließen offen war. Der Neustart öffnet sie wieder.</summary>
    public string? OpenFile => _filePath;

    public FrmDrums4me()
    {
        InitializeComponent();
        Lng.Apply(this, toolTip);
        Lng.Apply(trackNameMenu);
        Lng.Apply(templatesMenu);
        Lng.Apply(patternMenu);
        Lng.Apply(beatMenu);
        otherFolderDialog.Description = Lng.T(otherFolderDialog.Description);
        projectFolderDialog.Description = Lng.T(projectFolderDialog.Description);
        saveFileDialog.Filter = Lng.T(saveFileDialog.Filter);
        saveFileDialog.Title = Lng.T(saveFileDialog.Title);
        midiFileDialog.Filter = Lng.T(midiFileDialog.Filter);
        midiFileDialog.Title = Lng.T(midiFileDialog.Title);
        labelTrainerEvery.Text = Lng.T("TrainerEvery", labelTrainerEvery.Text);   // „alle“: Der Schlüssel „Alle“ ist schon vergeben
        buttonRedo.AccessibleName = Lng.T("Redo", buttonRedo.AccessibleName);   // „Wiederholen“ heißt sonst „Repeat“ wie bei der Abfolge
        _startColorMode = _settings.ColorMode;
        _savedProject = _project.Snapshot();
        _history = new UndoHistory(_project);
        _engine = new SequencerEngine(CurrentState());
    }

    /// <summary>Startet mit der angegebenen Datei statt mit der zuletzt benutzten.</summary>
    public FrmDrums4me(string? startFile) : this()
    {
        _startFile = startFile;
    }

    // ==================== Start und Ende ====================

    private void FrmDrums4me_Load(object? sender, EventArgs e)
    {
        Application.AddMessageFilter(this);
        _defaultSize = Size;
        RestoreWindow();
        if (Application.IsDarkModeEnabled)
        {
            // Die Trennlinien der Statuszeile wären auf Dunkel grell weiß.
            statusProjects.BorderSides = ToolStripStatusLabelBorderSides.None;
            statusTrainer.BorderSides = ToolStripStatusLabelBorderSides.None;
            statusBars.BorderSides = ToolStripStatusLabelBorderSides.None;
            statusTime.BorderSides = ToolStripStatusLabelBorderSides.None;

            // Die Trenner innerhalb eines Bereichs sollen auch auf Dunkel schwächer sein als die Bereichsgrenzen.
            lineCommands.BackColor = Color.FromArgb(56, 56, 56);
            lineWindowCommands.BackColor = lineCommands.BackColor;
            lineLatency.BackColor = lineCommands.BackColor;
            lineStartup.BackColor = lineCommands.BackColor;

        }
        Directory.CreateDirectory(KitFolder);
        ApplyProjectFolder();
        checkBoxFlash.Checked = _settings.FlashOnBar;
        TopMost = _settings.AlwaysOnTop;
        ShowQuickSwitches();
        _settings.CountInVolume = Math.Clamp(_settings.CountInVolume, (int)numericClickVolume.Minimum, (int)numericClickVolume.Maximum);
        numericClickVolume.Value = _settings.CountInVolume;
        _settings.OutputLatencyMs = Math.Clamp(_settings.OutputLatencyMs, (int)numericLatency.Minimum, (int)numericLatency.Maximum);
        numericLatency.Value = _settings.OutputLatencyMs;
        checkBoxOpenLast.Checked = _settings.OpenLastFile;
        FillNewProjectChoices();
        FillAudioDevices();
        projectBrowser.SetColumnWidths(_settings.ColumnWidths);
        comboMeter.Items.AddRange([.. Meter.All]);
        ShowColorMode();
        ShowLanguage();
        buttonOwnKits.AccessibleDescription = string.Format(Lng.T("Öffnet den Ordner für eigene Kits: {0}"), KitFolder);
        buttonInstalledKits.AccessibleDescription = string.Format(Lng.T("Öffnet den Ordner der installierten Kits: {0}"), SharedKitFolder);

        ActiveControl = buttonPlay;
        ScanKits();
        ShowKitCount();
        var opened = _startFile is not null
            ? LoadProjectFile(_startFile)
            : _settings.OpenLastFile && _settings.LastFile is { } lastFile && File.Exists(lastFile) && LoadProjectFile(lastFile);
        if (!opened)
        {
            ReplaceProject(NewProject(out var fromTemplate), fromTemplate);
        }

        if (_kits.Count == 0)
        {
            ShowNoKitsMessage();
        }
        UpdateRibbonHeight();
        PlaceFileCommands();
        PlaceTabMarker();
    }

    /// <summary>
    /// Eine Linie in der Akzentfarbe zeigt, welche Karte offen ist. Windows hebt die offene Karte nur durch einen etwas
    /// anderen Grund hervor, im Dunkelmodus sogar durch den dunkleren. Die Linie liegt am unteren Rand des Reiters.
    /// </summary>
    private void PlaceTabMarker()
    {
        if (ribbonTabs.SelectedIndex < 0)
        {
            return;
        }

        var tab = ribbonTabs.GetTabRect(ribbonTabs.SelectedIndex);
        var inset = LogicalToDeviceUnits(TabMarkerInset);
        var height = LogicalToDeviceUnits(TabMarkerHeight);
        tabMarker.BackColor = Theme.Accent;
        tabMarker.SetBounds(ribbonTabs.Left + tab.Left + inset, ribbonTabs.Top + tab.Bottom - height, tab.Width - (2 * inset), height);
    }

    /// <summary>
    /// Die Befehlsspalte der Karte „Datei“ beginnt direkt unter den Reitern, Band und Projektliste liegen rechts davon.
    /// Wie hoch die Reiter sind, steht erst zur Laufzeit fest. Danach hält der Anker die Spalte in Form.
    /// </summary>
    private void PlaceFileCommands()
    {
        var top = ribbonTabs.Top + ribbonTabs.GetTabRect(0).Bottom;
        panelFileCommands.SetBounds(0, top, panelFileCommands.Width, statusStrip.Top - top);
    }

    private void FrmDrums4me_Resize(object? sender, EventArgs e) => UpdateRibbonHeight();

    /// <summary>Reicht die Breite nicht, brechen die Gruppen der Karte um. Das Band wächst dann mit, damit alles erreichbar bleibt.</summary>
    private void UpdateRibbonHeight()
    {
        if (WindowState == FormWindowState.Minimized || ribbonTabs.SelectedTab?.Controls[0] is not FlowLayoutPanel flow)
        {
            return;
        }

        // Auf der Karte „Datei“ hält ein Innenabstand die Gruppen rechts der Befehlsspalte.
        var page = ribbonTabs.DisplayRectangle;
        var width = page.Width - ribbonTabs.SelectedTab.Padding.Horizontal;
        ShowTrailingDivider(flow, width);
        var height = (ribbonTabs.Height - page.Height) + flow.GetPreferredSize(new Size(width, 0)).Height + RibbonPagePadding;
        if (ribbonTabs.Height != height)
        {
            ribbonTabs.Height = height;
        }
    }

    /// <summary>
    /// Der Trenner nach der letzten Gruppe schließt die Karte nach rechts ab. Er erscheint nur, wenn dahinter
    /// sichtbar freier Platz bleibt. Reicht die Breite knapp nicht, stünde er sonst allein in einer neuen Bandzeile.
    /// </summary>
    private void ShowTrailingDivider(FlowLayoutPanel flow, int width)
    {
        var divider = (Control)flow.Controls[^1];
        var used = flow.Controls.Cast<Control>().Where(control => control != divider).Sum(control => control.Width + control.Margin.Horizontal);
        var visible = used + divider.Width + LogicalToDeviceUnits(TrailingSpace) <= width;
        if (divider.Visible != visible)
        {
            divider.Visible = visible;
        }
    }

    private void FrmDrums4me_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!ConfirmDiscard())
        {
            e.Cancel = true;
            return;
        }
        StopPlayback();
        StopPreview();
        Application.RemoveMessageFilter(this);
        _settings.ColumnWidths = projectBrowser.GetColumnWidths();
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.Window = new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height, WindowState == FormWindowState.Maximized);
        _settings.Save();
    }

    /// <summary>
    /// Setzt Größe und Lage vom letzten Mal. Wurde inzwischen ein Bildschirm abgebaut oder umgestellt,
    /// muss die Titelleiste noch sichtbar sein, sonst bleibt es bei der Standardlage.
    /// </summary>
    private void RestoreWindow()
    {
        if (_settings.Window is not { } window)
        {
            return;
        }

        var bounds = new Rectangle(window.X, window.Y, Math.Max(window.Width, MinimumSize.Width), Math.Max(window.Height, MinimumSize.Height));
        var titleBar = new Rectangle(bounds.X, bounds.Y, bounds.Width, SystemInformation.CaptionHeight);
        if (!Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(titleBar)))
        {
            return;
        }

        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        if (window.Maximized)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Im Abfolge-Feld nimmt Strg+Z die Texteingabe zurück, nicht die letzte Projektänderung.
        if (keyData is (Keys.Control | Keys.Z) or (Keys.Control | Keys.Y) && IsTyping)
        {
            return false;
        }

        if (keyData == Keys.Space && !IsTyping)
        {
            TogglePlayback();
            return true;
        }

        // Eine offene Auswahlliste schließt Esc selbst, das soll die Karte nicht wechseln.
        if (keyData == Keys.Escape && ribbonTabs.SelectedTab != tabPageStart && ActiveControl is not ComboBox { DroppedDown: true } && !projectBrowser.IsEditingName)
        {
            ribbonTabs.SelectedTab = tabPageStart;
            return true;
        }

        if (RunShortcut(keyData))
        {
            return true;
        }

        // Plus und Minus brauchen die anderen Elemente nicht, sie wirken überall außer in den Textfeldern.
        var tempoChange = keyData switch
        {
            Keys.Oemplus or Keys.Add => TempoStep,
            Keys.OemMinus or Keys.Subtract => -TempoStep,
            (Keys.Control | Keys.Oemplus) or (Keys.Control | Keys.Add) => TempoBigStep,
            (Keys.Control | Keys.OemMinus) or (Keys.Control | Keys.Subtract) => -TempoBigStep,
            _ => 0,
        };
        if (tempoChange != 0 && !IsTyping && CanEditProject)
        {
            numericTempo.Value = Math.Clamp(numericTempo.Value + tempoChange, numericTempo.Minimum, numericTempo.Maximum);
            return true;
        }

        var volumeChange = keyData switch
        {
            (Keys.Alt | Keys.Oemplus) or (Keys.Alt | Keys.Add) => VolumeStep,
            (Keys.Alt | Keys.OemMinus) or (Keys.Alt | Keys.Subtract) => -VolumeStep,
            _ => 0,
        };
        if (volumeChange != 0 && CanEditProject)
        {
            // Einen Regler dafür gibt es im Band nicht mehr, die Statuszeile zeigt den neuen Wert.
            _project.VolumePercent = Math.Clamp(_project.VolumePercent + volumeChange, 0, 100);
            ProjectEdited("volume");
            ShowNotice(string.Format(Lng.T("Gesamtlautstärke: {0} %"), _project.VolumePercent));
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Die Knöpfe liegen teils auf gerade verborgenen Karten, deshalb rufen die Tasten direkt die Befehle auf.</summary>
    private bool RunShortcut(Keys keyData)
    {
        Action? command = keyData switch
        {
            Keys.Control | Keys.N => () => ButtonNew_Click(this, EventArgs.Empty),
            Keys.Control | Keys.O => () => ribbonTabs.SelectedTab = projectBrowser.Visible ? tabPageStart : tabPageFile,

            // Wie in den Office-Programmen: Alt+D öffnet die Karte Datei, Esc führt zurück.
            Keys.Alt | Keys.D => () => ribbonTabs.SelectedTab = tabPageFile,
            Keys.Control | Keys.F => FocusSearch,
            Keys.Control | Keys.S => () => SaveProject(),
            Keys.Control | Keys.Shift | Keys.S => () => SaveProjectAs(),
            Keys.Control | Keys.Z => () => ButtonUndo_Click(this, EventArgs.Empty),
            Keys.Control | Keys.Y => () => ButtonRedo_Click(this, EventArgs.Empty),
            Keys.Control | Keys.T when !projectBrowser.Visible => () => ButtonTap_Click(this, EventArgs.Empty),

            // In Textfeldern löscht Strg+Entf das nächste Wort, das soll so bleiben.
            Keys.Control | Keys.Delete when CanEditProject && !IsTyping => () => ButtonClearPattern_Click(this, EventArgs.Empty),

            // In Text- und Zahlenfeldern kopieren diese Tasten wie gewohnt den Text.
            Keys.Control | Keys.C when CanEditProject && !IsTyping && ActiveControl is not NumericUpDown => CopySelection,
            Keys.Control | Keys.V when CanEditProject && !IsTyping && ActiveControl is not NumericUpDown => PasteClip,
            Keys.Control | Keys.Oemcomma => () => ribbonTabs.SelectedTab = tabPageSettings,
            Keys.F1 => () => Dialogs.ShowShortcuts(this),
            _ => null,
        };
        command?.Invoke();
        return command is not null;
    }

    /// <summary>Auf der Karte „Datei“ ist das Projekt verborgen. Änderungen daran blieben unbemerkt.</summary>
    private bool CanEditProject => !projectBrowser.Visible;

    /// <summary>Im Abfolge-Feld, in der Suche und beim Umbenennen in der Projektliste gehören die Tasten dem Text.</summary>
    private bool IsTyping => ActiveControl is TextBox || projectBrowser.IsEditingName;

    // ==================== Projektübersicht ====================

    /// <summary>Der andere Ordner gilt nur für die Übersicht und bis zum Programmende. Der Speicherort in den Einstellungen bleibt.</summary>
    private void ButtonOtherFolder_Click(object? sender, EventArgs e)
    {
        otherFolderDialog.InitialDirectory = BrowserFolder;
        if (otherFolderDialog.ShowDialog(this) == DialogResult.OK)
        {
            var chosen = otherFolderDialog.SelectedPath;
            _otherFolder = string.Equals(chosen, _projectFolder, StringComparison.OrdinalIgnoreCase) ? null : chosen;
            UpdateDefaultFolderButton();
            UseWaitCursor = true;
            try
            {
                RefreshProjectBrowser();
            }
            finally
            {
                UseWaitCursor = false;
            }
            FocusProjectList();
        }
    }
    /// <summary>Zurück vom anderen Ordner zum Speicherort aus den Einstellungen, ohne dessen Pfad kennen zu müssen.</summary>
    private void ButtonDefaultFolder_Click(object? sender, EventArgs e)
    {
        _otherFolder = null;
        UpdateDefaultFolderButton();
        RefreshProjectBrowser();
        FocusProjectList();
    }

    /// <summary>
    /// Der Hinweis in der Statuszeile nennt den Pfad. Der Knopf bleibt immer bedienbar: Gesperrte flache Knöpfe
    /// malt der Dunkelmodus mit hellem Hintergrund. Im Speicherort liest ein Klick die Liste einfach neu ein.
    /// </summary>
    private void UpdateDefaultFolderButton()
    {
        buttonDefaultFolder.AccessibleDescription = _otherFolder is null
            ? string.Format(Lng.T("Zeigt die Projekte im Speicherort aus den Einstellungen: {0}"), _projectFolder)
            : string.Format(Lng.T("Zeigt wieder die Projekte im Speicherort aus den Einstellungen: {0}"), _projectFolder);
    }

    /// <summary>Ein langer Pfad würde die Anzahl aus der Statuszeile drängen. Dann steht nur der Ordnername da, der ganze Pfad im Tooltip.</summary>
    private void ProjectBrowser_CountChanged(object? sender, EventArgs e)
    {
        var folder = BrowserFolder;
        var shown = folder.Length <= MaxStatusPathLength ? folder : $"…\\{Path.GetFileName(folder.TrimEnd('\\'))}";
        statusProjects.Text = string.Format(Lng.T("{0} in {1}"), projectBrowser.CountText, shown);
        statusProjects.ToolTipText = folder;
    }

    private void ProjectBrowser_ProjectChosen(object? sender, string path)
    {
        // Das geladene, unveränderte Projekt muss nicht neu geladen werden.
        if (!_dirty && string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase))
        {
            ShowProjectBrowser(false);
        }
        else if (ConfirmOpen(path))
        {
            LoadProjectFile(path);
        }
    }

    /// <summary>Die Karte „Datei“ zeigt statt des Rasters die Projektliste. Bearbeiten ist währenddessen gesperrt, man sieht ja nichts davon.</summary>
    private void RibbonTabs_SelectedIndexChanged(object? sender, EventArgs e)
    {
        PlaceTabMarker();
        UpdateRibbonHeight();
        var show = ribbonTabs.SelectedTab == tabPageFile;
        if (show != projectBrowser.Visible)
        {
            SuspendLayout();
            stepGrid.Visible = !show;
            projectBrowser.Visible = show;
            panelFileCommands.Visible = show;
            statusProjects.Visible = show;
            ResumeLayout();
            UpdateUndoMenu();
            if (show)
            {
                RefreshProjectBrowser();
            }
        }

        if (show)
        {
            FocusProjectList();
        }
        else if (ribbonTabs.SelectedTab == tabPageStart)
        {
            buttonPlay.Focus();
        }
    }

    /// <summary>Wechselt von jeder Karte zur Suche. Der vorhandene Suchtext ist markiert und wird beim Tippen ersetzt.</summary>
    private void FocusSearch()
    {
        ribbonTabs.SelectedTab = tabPageFile;
        textBoxSearch.Focus();
        textBoxSearch.SelectAll();
    }

    /// <summary>Die markierte Zeile ist das aktuelle oder letzte Projekt. Enter öffnet es, Pfeiltasten und Tippen wählen ein anderes. Ohne Projekte bleibt nur die Suche.</summary>
    private void ProjectBrowser_RenameRequested(object? sender, ProjectRename e)
    {
        if (!ProjectFiles.TryGetRenameTarget(e.FilePath, e.NewName, out var target, out var problem))
        {
            Dialogs.Warning(this, Lng.T("Das Projekt wurde nicht umbenannt."), problem);
            return;
        }
        if (target == e.FilePath)
        {
            return;
        }

        try
        {
            File.Move(e.FilePath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(this, Lng.T("Das Projekt wurde nicht umbenannt."), ex.Message);
            return;
        }

        if (IsSameFile(_filePath, e.FilePath))
        {
            _filePath = target;
            UpdateTitle();
        }
        if (IsSameFile(_settings.LastFile, e.FilePath))
        {
            RememberFile(target);
        }
        RefreshProjectBrowser(target);
        FocusProjectList();
    }

    private void ProjectBrowser_DuplicateRequested(object? sender, string path)
    {
        var target = ProjectFiles.DuplicateTarget(path);
        try
        {
            File.Copy(path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(this, Lng.T("Das Projekt wurde nicht kopiert."), ex.Message);
            return;
        }

        RefreshProjectBrowser(target);
        FocusProjectList();
        ShowNotice(string.Format(Lng.T("„{0}“ angelegt. Mit F2 gibst du ihm einen Namen."), Path.GetFileNameWithoutExtension(target)));
    }

    /// <summary>Ein gelöschtes offenes Projekt bleibt offen, nur ohne Datei. Schließen fragt dann, ob du es speichern willst.</summary>
    private void ProjectBrowser_DeleteRequested(object? sender, string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var isOpen = IsSameFile(_filePath, path);
        if (!Dialogs.AskMoveToRecycleBin(this, name, isOpen))
        {
            return;
        }

        var neighbor = projectBrowser.NeighborOf(path);
        try
        {
            ProjectFiles.MoveToRecycleBin(this, path);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException ex)
        {
            Dialogs.Error(this, Lng.T("Das Projekt wurde nicht gelöscht."), ex.Message);
            return;
        }

        if (isOpen)
        {
            _filePath = null;
            _savedProject = Project.CreateEmpty();
            _dirty = CurrentChanges().Count > 0;
            UpdateTitle();
        }
        if (IsSameFile(_settings.LastFile, path))
        {
            RememberFile(null);
        }
        RefreshProjectBrowser(neighbor);
        FocusProjectList();
        ShowNotice(string.Format(Lng.T("„{0}“ liegt jetzt im Papierkorb."), name));
    }

    private void ProjectBrowser_NoticeRequested(object? sender, string text) => ShowNotice(text);

    private static bool IsSameFile(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void FocusProjectList()
    {
        if (!projectBrowser.FocusList())
        {
            textBoxSearch.Focus();
        }
    }

    private void ShowProjectBrowser(bool show) => ribbonTabs.SelectedTab = show ? tabPageFile : tabPageStart;

    private string BrowserFolder => _otherFolder ?? _projectFolder;

    /// <param name="select">Die Zeile, die markiert sein soll. Ohne Angabe ist es das offene oder zuletzt benutzte Projekt.</param>
    private void RefreshProjectBrowser(string? select = null)
    {
        projectBrowser.ShowsTemplates = string.Equals(BrowserFolder, SharedTemplateFolder, StringComparison.OrdinalIgnoreCase);
        projectBrowser.SetEntries(ProjectIndex.Scan(BrowserFolder, _kits.Select(kit => kit.Name)), select ?? _filePath ?? _settings.LastFile);
        _fillingFilters = true;
        FillFilter(comboFilterKit, projectBrowser.KitNames);
        FillFilter(comboFilterMeter, projectBrowser.MeterNames);
        _fillingFilters = false;
        BrowserFilter_Changed(this, EventArgs.Empty);
    }

    /// <summary>Die gewählten Filter bleiben stehen, solange es den Wert noch gibt.</summary>
    private static void FillFilter(ComboBox combo, IEnumerable<string> values)
    {
        var selected = combo.SelectedItem as string;
        combo.Items.Clear();
        combo.Items.Add(AllFilterItems);
        foreach (var value in values)
        {
            combo.Items.Add(value);
        }
        combo.SelectedItem = selected is not null && combo.Items.Contains(selected) ? selected : AllFilterItems;
    }

    private void BrowserFilter_Changed(object? sender, EventArgs e)
    {
        if (!_fillingFilters)
        {
            projectBrowser.SetFilter(textBoxSearch.Text, FilterValue(comboFilterKit), FilterValue(comboFilterMeter));
        }
    }

    private static string? FilterValue(ComboBox combo) => combo.SelectedItem is string value && value != AllFilterItems ? value : null;

    private void TextBoxSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            projectBrowser.OpenSelected();
        }
        else if (e.KeyCode == Keys.Down)
        {
            e.Handled = true;
            projectBrowser.FocusList();
        }
    }

    // ==================== Wiedergabe ====================

    private void ButtonPlay_Click(object? sender, EventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        // Wer selbst startet oder stoppt, übernimmt; ein anstehender Neustart nach einem Geräteausfall entfällt dann.
        restartTimer.Stop();
        if (_output is null)
        {
            StartPlayback();
        }
        else
        {
            StopPlayback();
        }
    }

    /// <summary>
    /// Spielt über das gewählte Gerät. Ist es nicht angeschlossen, über den Windows-Standard, damit das Üben nicht daran scheitert.
    /// Die Auswahl stellt sich dann ebenfalls auf den Windows-Standard um, siehe <see cref="FillAudioDevices"/>.
    /// </summary>
    private WasapiPlayer CreateOutput(out MMDevice? device)
    {
        device = AudioDevices.Open(_settings.AudioDeviceId);
        if (device is null && !string.IsNullOrEmpty(_settings.AudioDeviceId))
        {
            FillAudioDevices();
        }

        var builder = new WasapiPlayerBuilder();
        if (device is not null)
        {
            builder = builder.WithDevice(device);
        }
        return builder
            .WithSharedMode()
            .WithEventSync()
            .WithLatency(_settings.OutputLatencyMs)
            .WithMmcssThreadPriority("Pro Audio")
            .Build();
    }

    /// <param name="reportErrors">Bei false meldet der Aufrufer einen Fehler selbst. Liefert, ob die Wiedergabe läuft.</param>
    private bool StartPlayback(bool reportErrors = true)
    {
        StopPreview();
        WasapiPlayer? output = null;
        MMDevice? device = null;
        try
        {
            output = CreateOutput(out device);
            output.PlaybackStopped += Output_PlaybackStopped;
            _engine.Rewind();

            // Schon beim Vorzählen ist das Pattern zu sehen, mit dem die Abfolge beginnt.
            if (_sequenceActive && _project.FirstSequencePattern is { } first && first != _project.ActivePattern)
            {
                ShowPattern(first);
            }
            _flashedBar = -1;
            output.Init(_engine.ToWaveProvider());
            output.Play();
            _output = output;
            _outputDevice = device;
            KeepScreenOn(true);
            buttonPlay.Text = StopSymbol;
            buttonPlay.AccessibleName = Lng.T("Stopp");
            toolTip.SetToolTip(buttonPlay, Lng.T("Stopp (Leertaste)"));
            _trainerBpm = _project.Bpm;
            _playStart = Stopwatch.GetTimestamp();
            playheadTimer.Start();
            UpdatePatternButtons();
            UpdateTrainerStatus();
            UpdatePracticeStatus();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            output?.Dispose();
            device?.Dispose();
            if (reportErrors)
            {
                Dialogs.Error(this, Lng.T("Die Audioausgabe konnte nicht gestartet werden."), ex.Message);
            }
            return false;
        }
        return true;
    }

    private void StopPlayback()
    {
        if (_output is null)
        {
            return;
        }

        _output.PlaybackStopped -= Output_PlaybackStopped;
        _output.Dispose();
        _output = null;
        _outputDevice?.Dispose();
        _outputDevice = null;
        KeepScreenOn(false);
        playheadTimer.Stop();
        stepGrid.PlayStep = -1;
        stepGrid.BarFlash = false;
        ShowCountIn(0);
        buttonPlay.Text = PlaySymbol;
        buttonPlay.AccessibleName = Lng.T("Start");
        toolTip.SetToolTip(buttonPlay, Lng.T("Start (Leertaste)"));
        UpdatePatternButtons();
        UpdatePatternCaption();
        UpdateTrainerStatus();
    }

    // ==================== Probehören ====================

    private void StepGrid_TrackNameClicked(object? sender, Drums4me.Controls.TrackNameEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            PreviewTrack(e.Track);
        }
        else if (e.Button == MouseButtons.Right)
        {
            _menuTrack = e.Track;
            renameTrackToolStripMenuItem.Enabled = _kit.IsOwn;
            renameTrackToolStripMenuItem.Text = _kit.IsOwn ? RenameCaption : RenameLockedCaption;
            trackNameMenu.Show(stepGrid, e.Location);
        }
    }

    private void PreviewTrackToolStripMenuItem_Click(object? sender, EventArgs e) => PreviewTrack(_menuTrack);

    /// <summary>Spielt den Klang einer Spur einmal mit ihren Einstellungen. Während der Wiedergabe mischt er sich dazu.</summary>
    private void PreviewTrack(int track)
    {
        if (!_kit.HasTrack(track))
        {
            return;
        }

        PreviewSound(EngineState.From(_project, _kit).Tracks[track]);
    }

    private void PreviewSound(EngineTrack sound)
    {
        if (_output is not null || _previewOutput is not null)
        {
            _engine.Preview(sound);
            return;
        }

        WasapiPlayer? output = null;
        MMDevice? device = null;
        try
        {
            output = CreateOutput(out device);
            output.PlaybackStopped += PreviewOutput_PlaybackStopped;
            _engine.BeginPreview(sound);
            output.Init(_engine.ToWaveProvider());
            output.Play();
            _previewOutput = output;
            _previewDevice = device;
            previewTimer.Start();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            output?.Dispose();
            device?.Dispose();
            Dialogs.Error(this, Lng.T("Die Audioausgabe konnte nicht gestartet werden."), ex.Message);
        }
    }

    private void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        if (_engine.IsFinished)
        {
            StopPreview();
        }
    }

    private void PreviewOutput_PlaybackStopped(object? sender, StoppedEventArgs e) => StopPreview();

    private void StopPreview()
    {
        if (_previewOutput is null)
        {
            return;
        }

        _previewOutput.PlaybackStopped -= PreviewOutput_PlaybackStopped;
        _previewOutput.Dispose();
        _previewOutput = null;
        _previewDevice?.Dispose();
        _previewDevice = null;
        previewTimer.Stop();
    }

    /// <summary>
    /// Gewolltes Stoppen meldet sich vorher ab: Dieses Ereignis bedeutet, dass das Audiogerät weggefallen ist.
    /// Neu gestartet wird erst nach einer Pause, denn solange Windows umbaut, gelten gerade entfernte Geräte noch als vorhanden.
    /// </summary>
    private void Output_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        StopPlayback();
        if (e.Exception is null)
        {
            return;
        }

        // Fällt das Gerät immer wieder aus, ist etwas grundsätzlich nicht in Ordnung: dann lieber melden als endlos neu starten.
        var now = Stopwatch.GetTimestamp();
        if (now - _firstDeviceLoss > DeviceLossWindowSeconds * Stopwatch.Frequency)
        {
            _firstDeviceLoss = now;
            _deviceLosses = 0;
        }
        if (++_deviceLosses > MaxDeviceLosses)
        {
            Dialogs.Warning(this, Lng.T("Die Audioausgabe wurde unterbrochen."), e.Exception.Message);
            return;
        }

        _deviceLossMessage = e.Exception.Message;
        _restartTries = 0;
        ShowNotice(Lng.T("Das Ausgabegerät ist weggefallen. Die Wiedergabe startet gleich neu …"));
        restartTimer.Start();
    }

    private void RestartTimer_Tick(object? sender, EventArgs e)
    {
        if (_output is not null)
        {
            restartTimer.Stop();
            return;
        }

        _restartTries++;
        if (StartPlayback(reportErrors: false))
        {
            restartTimer.Stop();
            if (string.IsNullOrEmpty(_settings.AudioDeviceId))
            {
                ShowNotice(Lng.T("Das Ausgabegerät ist weggefallen, die Wiedergabe läuft über den Windows-Standard weiter."));
            }
        }
        else if (_restartTries >= MaxRestartTries)
        {
            restartTimer.Stop();
            Dialogs.Warning(this, Lng.T("Die Audioausgabe wurde unterbrochen."), _deviceLossMessage ?? string.Empty);
        }
    }
    private void PlayheadTimer_Tick(object? sender, EventArgs e)
    {
        if (_engine.IsFinished)
        {
            StopPlayback();
            return;
        }

        // Während einer Abfolge zeigt das Raster immer das gerade klingende Pattern.
        var playing = _engine.CurrentPattern;
        if (_sequenceActive && playing >= 0 && playing != _project.ActivePattern)
        {
            ShowPattern(playing);
        }
        stepGrid.PlayStep = _engine.CurrentStep;
        UpdatePatternCaption();
        ShowCountIn(_engine.CountInBar);
        UpdateBarFlash();
        if (_engine.CurrentStep >= 0)
        {
            _trainerBpm = _engine.CurrentBpm;
        }
        UpdateTrainerStatus();
        UpdatePracticeStatus();
    }

    // ==================== Statuszeile ====================

    /// <summary>Takt und Spielzeit seit dem Start. Nach dem Stoppen bleiben sie stehen, die Zeit beginnt nach dem Vorzählen.</summary>
    private void UpdatePracticeStatus()
    {
        var now = Stopwatch.GetTimestamp();
        if (_engine.BarsPlayed == 0)
        {
            _playStart = now;
        }

        var time = TimeSpan.FromSeconds((now - _playStart) / Stopwatch.Frequency);
        var clock = time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
        SetStatusText(statusBars, string.Format(Lng.T("Takt {0}"), _engine.BarsPlayed));
        SetStatusText(statusTime, string.Format(Lng.T("Spielzeit {0}"), clock));
    }

    private static void SetStatusText(ToolStripStatusLabel label, string text)
    {
        if (label.Text != text)
        {
            label.Text = text;
        }
    }

    /// <summary>Links steht, was das Element unter der Maus tut. Ein Eingabefehler hat Vorrang, bis er behoben ist, eine Meldung für einige Sekunden.</summary>
    private void UpdateStatusHint()
    {
        SetStatusText(statusHint, _statusError ?? _notice ?? _hoverHint ?? string.Empty);
        statusHint.ForeColor = _statusError is null ? SystemColors.ControlText : Theme.Error;
    }

    /// <summary>Beobachtet die Maus an einer Stelle, denn etliche Elemente wie Zahlenfelder melden sie nicht zuverlässig selbst.</summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg == WmMouseMove)
        {
            var point = new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
            _hoverHint = HintOf(Control.FromChildHandle(m.HWnd), point);
            UpdateStatusHint();
        }
        else if (m.Msg == WmMouseLeave && !ClientRectangle.Contains(PointToClient(Cursor.Position)))
        {
            _hoverHint = null;
            UpdateStatusHint();
        }
        return false;
    }

    private string? HintOf(Control? control, Point point)
    {
        if (control == stepGrid)
        {
            return stepGrid.HintAt(point);
        }

        // Ausgeschaltete Elemente bekommen keine Mausmeldungen, die gehen an die Gruppe.
        if (control is Panel group)
        {
            control = group.GetChildAtPoint(point) ?? group;
        }

        for (; control is not null && control != this; control = control.Parent)
        {
            if (!string.IsNullOrEmpty(control.AccessibleDescription))
            {
                return control.AccessibleDescription;
            }
        }
        return null;
    }

    /// <summary>Blitzt, sobald das Audiogerät den Taktanfang erreicht hat, und damit passend zum Ton statt zur Berechnung.</summary>
    private void UpdateBarFlash()
    {
        if (!_settings.FlashOnBar || _output is null)
        {
            stepGrid.BarFlash = false;
            return;
        }

        long played;
        try
        {
            played = _output.GetPosition() / _output.OutputWaveFormat.BlockAlign;
        }
        catch (COMException)
        {
            return;   // das Gerät ist gerade weggefallen, PlaybackStopped kümmert sich darum
        }

        var now = Stopwatch.GetTimestamp();
        var barStart = _engine.LastBarStart;
        if (barStart >= 0 && barStart != _flashedBar && played >= barStart)
        {
            _flashedBar = barStart;
            _flashEnd = now + (BarFlashMs * Stopwatch.Frequency / 1000);
            stepGrid.BarFlash = true;
        }
        else if (now >= _flashEnd)
        {
            stepGrid.BarFlash = false;
        }
    }

    private void ShowCountIn(int bar)
    {
        var text = bar > 0 ? string.Format(Lng.T("Takt {0}/{1}"), bar, _project.CountInBars) : CountInCaption;
        if (labelCountIn.Text != text)
        {
            labelCountIn.Text = text;
        }
    }

    private void NumericCountIn_ValueChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi)
        {
            _project.CountInBars = (int)numericCountIn.Value;
            ProjectEdited("countin");
        }
    }

    private void CheckBoxTrainer_CheckedChanged(object? sender, EventArgs e)
    {
        EnableTrainerFields();
        if (_updatingUi)
        {
            return;
        }

        _project.TrainerEnabled = checkBoxTrainer.Checked;
        _trainerBpm = _output is null ? 0 : _project.Bpm;

        // Ein Ziel unter dem Starttempo hätte keine Wirkung.
        if (_project.TrainerEnabled && _project.TrainerTargetBpm <= _project.Bpm)
        {
            _project.TrainerTargetBpm = Math.Min(_project.Bpm + TrainerDefaultRange, Project.MaxBpm);
            _updatingUi = true;
            numericTrainerTarget.Value = _project.TrainerTargetBpm;
            _updatingUi = false;
        }
        ProjectEdited();
        UpdateTrainerStatus();
    }

    private void NumericTrainer_ValueChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi)
        {
            _project.TrainerStepBpm = (int)numericTrainerStep.Value;
            _project.TrainerEveryBars = (int)numericTrainerBars.Value;
            _project.TrainerTargetBpm = (int)numericTrainerTarget.Value;
            ProjectEdited("trainer");
            UpdateTrainerStatus();
        }
    }

    private void EnableTrainerFields()
    {
        numericTrainerStep.Enabled = checkBoxTrainer.Checked;
        numericTrainerBars.Enabled = checkBoxTrainer.Checked;
        numericTrainerTarget.Enabled = checkBoxTrainer.Checked;
    }

    /// <summary>Das Tempo des Trainers steht in der Statuszeile. Nach dem Stoppen bleibt das erreichte Tempo sichtbar.</summary>
    private void UpdateTrainerStatus()
    {
        var text = !_project.TrainerEnabled || _trainerBpm == 0
            ? string.Empty
            : string.Format(_output is null ? Lng.T("Tempotrainer: zuletzt {0} BPM") : Lng.T("Tempotrainer: jetzt {0} BPM"), _trainerBpm)
                + (_trainerBpm >= _project.TrainerTargetBpm ? Lng.T(", Ziel erreicht") : string.Empty);

        SetStatusText(statusTrainer, text);
        statusTrainer.Visible = text.Length > 0;
    }

    private void CheckBoxOpenLast_CheckedChanged(object? sender, EventArgs e)
    {
        if (_settings.OpenLastFile != checkBoxOpenLast.Checked)
        {
            _settings.OpenLastFile = checkBoxOpenLast.Checked;
            _settings.Save();
        }
    }

    /// <summary>Die Beschriftung steht über dem Schalter, ein Klick darauf schaltet wie bei einer gewöhnlichen Checkbox.</summary>
    private void NumericClickVolume_ValueChanged(object? sender, EventArgs e)
    {
        var volume = (int)numericClickVolume.Value;
        if (_settings.CountInVolume != volume)
        {
            _settings.CountInVolume = volume;
            _settings.Save();
            PublishState();
            PreviewSound(SequencerEngine.CountInClick(volume / 100f));   // so hört man gleich, wie laut das Vorzählen jetzt ist
        }
    }

    private void NumericLatency_ValueChanged(object? sender, EventArgs e)
    {
        var latency = (int)numericLatency.Value;
        buttonLatencyDefault.Enabled = latency != AppSettings.DefaultOutputLatencyMs;
        if (_settings.OutputLatencyMs == latency)
        {
            return;
        }

        _settings.OutputLatencyMs = latency;
        _settings.Save();

        // Eine laufende Wiedergabe beginnt mit dem neuen Puffer von vorn.
        StopPreview();
        if (_output is not null)
        {
            StopPlayback();
            StartPlayback();
        }
    }

    private void ButtonLatencyDefault_Click(object? sender, EventArgs e) => numericLatency.Value = AppSettings.DefaultOutputLatencyMs;

    private void ButtonTopMost_Click(object? sender, EventArgs e)
    {
        _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
        _settings.Save();
        TopMost = _settings.AlwaysOnTop;
        ShowQuickSwitches();
    }

    private void ButtonKeepScreenOn_Click(object? sender, EventArgs e)
    {
        _settings.KeepScreenOn = !_settings.KeepScreenOn;
        _settings.Save();
        KeepScreenOn(_output is not null);
        ShowQuickSwitches();
    }

    /// <summary>Die beiden Knöpfe sind Schalter: Zeichen und Hinweis zeigen, ob sie gerade ein- oder ausgeschaltet sind.</summary>
    private void ShowQuickSwitches()
    {
        toolTip.SetToolTip(buttonTopMost, _settings.AlwaysOnTop ? Lng.T("Immer im Vordergrund: ein") : Lng.T("Immer im Vordergrund: aus"));
        toolTip.SetToolTip(buttonKeepScreenOn, _settings.KeepScreenOn ? Lng.T("Bildschirm beim Spielen anlassen: ein") : Lng.T("Bildschirm beim Spielen anlassen: aus"));
        buttonTopMost.Invalidate();
        buttonKeepScreenOn.Invalidate();
    }

    // Die beiden Schalter in der Leiste der Schnellbefehle zeichnen ihr Zeichen selbst. So folgt es dem Zustand,
    // der Bildschirmauflösung und der dunklen Darstellung, was ein fertiges Bild nicht könnte. Eingeschaltet trägt
    // das Zeichen die Akzentfarbe. Es sind Knöpfe wie ihre Nachbarn: Als Schalter-Controls zeichnete die dunkle
    // Darstellung sie selbst, und das Zeichen fehlte.

    /// <summary>Eine Pinnnadel: schräg, solange das Fenster frei ist, senkrecht eingesteckt, wenn es im Vordergrund bleibt.</summary>
    private void ButtonTopMost_Paint(object? sender, PaintEventArgs e)
    {
        var state = e.Graphics.Save();
        var graphics = BeginGlyph(buttonTopMost, _settings.AlwaysOnTop, e.Graphics, out var pen, out var brush);
        if (!_settings.AlwaysOnTop)
        {
            graphics.RotateTransform(45f);
        }
        graphics.DrawLine(pen, -3f, -6.5f, 3f, -6.5f);          // Kopf
        graphics.FillRectangle(brush, -1.8f, -6f, 3.6f, 5.5f);  // Schaft
        graphics.DrawLine(pen, -4.5f, -0.5f, 4.5f, -0.5f);      // Kragen
        graphics.DrawLine(pen, 0f, 0f, 0f, 6.5f);               // Nadel
        pen.Dispose();
        brush.Dispose();
        e.Graphics.Restore(state);
    }

    /// <summary>Ein Bildschirm: hell gefüllt, wenn er beim Spielen an bleibt, sonst nur der Umriss.</summary>
    private void ButtonKeepScreenOn_Paint(object? sender, PaintEventArgs e)
    {
        var state = e.Graphics.Save();
        var graphics = BeginGlyph(buttonKeepScreenOn, _settings.KeepScreenOn, e.Graphics, out var pen, out var brush);
        var screen = new RectangleF(-6.5f, -6f, 13f, 9f);
        if (_settings.KeepScreenOn)
        {
            graphics.FillRectangle(brush, screen);
        }
        graphics.DrawRectangle(pen, screen.X, screen.Y, screen.Width, screen.Height);
        graphics.DrawLine(pen, 0f, 3.5f, 0f, 6f);       // Fuß
        graphics.DrawLine(pen, -3.5f, 6.5f, 3.5f, 6.5f);
        pen.Dispose();
        brush.Dispose();
        e.Graphics.Restore(state);
    }

    /// <summary>Stellt die Zeichenfläche so ein, dass die Mitte des Schalters der Ursprung ist und eine Einheit ein Pixel bei 100 %.</summary>
    private static Graphics BeginGlyph(Button box, bool on, Graphics graphics, out Pen pen, out SolidBrush brush)
    {
        // Auf dem dunklen Knopf wäre die Akzentfarbe von Windows oft zu dunkel, dort gilt ein helleres Blau.
        var color = !on ? SystemColors.ControlText : Application.IsDarkModeEnabled ? Color.FromArgb(104, 172, 244) : Theme.Accent;
        pen = new Pen(color, 1.5f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        brush = new SolidBrush(color);
        var scale = box.DeviceDpi / 96f;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.TranslateTransform(box.Width / 2f, box.Height / 2f);
        graphics.ScaleTransform(scale, scale);
        return graphics;
    }

    /// <summary>Auf einem leeren Schritt gibt es keine Stärke zu wechseln. Statt nichts zu tun, sagt das Programm, wie es geht.</summary>
    private void StepGrid_EmptyStepRightClicked(object? sender, MouseEventArgs e) =>
        toolTip.Show(Lng.T("Hier steht noch kein Schlag. Ein Linksklick setzt einen. Der Rechtsklick wechselt dann seine Stärke: normal, betont, leise."),
            stepGrid, e.X + 14, e.Y + 18, EmptyStepHintMs);

    /// <summary>Der Hinweis zum leeren Schritt soll nicht stehen bleiben, wenn es im Raster schon weitergeht.</summary>
    private void StepGrid_MouseDown(object? sender, MouseEventArgs e) => toolTip.Hide(stepGrid);

    /// <summary>
    /// Beim Üben berührt niemand Maus oder Tastatur, Windows schaltete deshalb mitten im Spielen den Bildschirm ab.
    /// Der Wunsch gilt nur, solange die Wiedergabe läuft, und nur, wenn er in den Einstellungen eingeschaltet ist.
    /// </summary>
    private void KeepScreenOn(bool playing) => NativeMethods.SetThreadExecutionState(
        playing && _settings.KeepScreenOn ? NativeMethods.ExecutionContinuous | NativeMethods.ExecutionDisplayRequired : NativeMethods.ExecutionContinuous);


    private void CheckBoxFlash_CheckedChanged(object? sender, EventArgs e)
    {
        if (_settings.FlashOnBar != checkBoxFlash.Checked)
        {
            _settings.FlashOnBar = checkBoxFlash.Checked;
            _settings.Save();
        }
    }

    private void ShowPattern(int pattern)
    {
        _project.ActivePattern = pattern;
        _updatingUi = true;
        PatternButtons[pattern].Checked = true;
        _updatingUi = false;
        BindGrid();
    }

    /// <summary>Zeigt das aktive Pattern im Raster und seine Taktart in der Auswahl.</summary>
    private void BindGrid()
    {
        stepGrid.Bind(_kit.TrackNames, _project.Tracks, _project.ActiveSteps, _project.ActiveMeter);
        UpdatePatternCaption();

        var wasUpdating = _updatingUi;
        _updatingUi = true;
        comboMeter.SelectedItem = _project.ActiveMeter;
        _updatingUi = wasUpdating;
    }

    /// <summary>Oben links im Raster: das gezeigte Pattern, während einer Abfolge auch der wievielte Takt darin gerade spielt.</summary>
    private void UpdatePatternCaption()
    {
        var length = _project.ActiveSequence.Length;
        var index = _output is null ? -1 : _engine.CurrentSequenceIndex;
        var position = _sequenceActive && index >= 0 && index < length ? $"{index + 1}/{length}" : string.Empty;

        // In einem stummen Takt der Abfolge steht dort „Pause“. Das Raster zeigt weiter das Pattern davor.
        var silent = _output is not null && _engine.IsSilentBar;
        stepGrid.SetPatternCaption(silent ? Lng.T("Pause") : $"Pattern {_project.ActivePattern + 1}", position);
    }

    private void ComboMeter_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && comboMeter.SelectedItem is Meter meter)
        {
            _project.Patterns[_project.ActivePattern].MeterName = meter.Name;
            BindGrid();
            ProjectEdited();
        }
    }

    /// <summary>Solange eine Abfolge spielt, bestimmt sie das Pattern. Von Hand lässt es sich dann nicht wählen.</summary>
    private void UpdatePatternButtons()
    {
        var enabled = _output is null || !_sequenceActive;
        foreach (var button in PatternButtons)
        {
            button.Enabled = enabled;
        }
        comboMeter.Enabled = enabled;
    }

    // ==================== Bedienelemente ====================

    private void NumericTempo_ValueChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi)
        {
            _project.Bpm = (int)numericTempo.Value;
            ProjectEdited("tempo");
        }
    }

    private void ButtonTap_Click(object? sender, EventArgs e)
    {
        // Das eigene Metronom würde sonst mitgehört und das Ergebnis bestimmen.
        StopPlayback();
        StopPreview();
        using var dialog = new FrmTempo();
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            numericTempo.Value = dialog.Bpm;
        }
    }

    /// <summary>
    /// Der Knopf zeichnet seine Beschriftung selbst: oben groß die Frage nach dem Tempo, wie man sie aus Noten kennt,
    /// darunter in normaler Größe das Wort, das Musiker für die Funktion kennen. Ein Knopf hat sonst nur eine Schriftgröße.
    /// </summary>
    private void ButtonTap_Paint(object? sender, PaintEventArgs e)
    {
        const TextFormatFlags Flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        using var large = new Font(buttonTap.Font.FontFamily, buttonTap.Font.SizeInPoints * TapSignScale);
        var sign = TextRenderer.MeasureText(e.Graphics, TapSign, large, Size.Empty, Flags);
        var word = TextRenderer.MeasureText(e.Graphics, TapWord, buttonTap.Font, Size.Empty, Flags);
        var top = (buttonTap.Height - sign.Height - word.Height) / 2;
        var color = buttonTap.Enabled ? buttonTap.ForeColor : SystemColors.GrayText;
        TextRenderer.DrawText(e.Graphics, TapSign, large, new Rectangle(0, top, buttonTap.Width, sign.Height), color, Flags);
        TextRenderer.DrawText(e.Graphics, TapWord, buttonTap.Font, new Rectangle(0, top + sign.Height, buttonTap.Width, word.Height), color, Flags);
    }

    private void RadioSwing_CheckedChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && sender is RadioButton { Checked: true })
        {
            _project.Swing = radioSwingSixteenths.Checked ? SwingFeel.Sixteenths : radioSwingEighths.Checked ? SwingFeel.Eighths : SwingFeel.Straight;
            ProjectEdited();
        }
    }

    private void ComboKit_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && comboKit.SelectedItem is DrumKit kit)
        {
            UseKit(kit);
            _project.KitName = kit.Name;
            BindGrid();
            ProjectEdited();
        }
    }

    private void RadioPattern_CheckedChanged(object? sender, EventArgs e)
    {
        if (_updatingUi || sender is not RadioButton { Checked: true } radio)
        {
            return;
        }

        _project.ActivatePattern(Array.IndexOf(PatternButtons, radio));
        BindGrid();
        ProjectEdited();
    }

    private void CheckBoxSequence_CheckedChanged(object? sender, EventArgs e)
    {
        textBoxSequence.Enabled = checkBoxSequence.Checked;
        if (_updatingUi)
        {
            return;
        }

        _project.SequenceEnabled = checkBoxSequence.Checked;
        _project.PrepareSequencePatterns();
        ProjectEdited();
        if (checkBoxSequence.Checked && textBoxSequence.TextLength == 0)
        {
            textBoxSequence.Focus();
        }
    }

    private void CheckBoxRepeat_CheckedChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi)
        {
            _project.SequenceRepeat = checkBoxRepeat.Checked;
            ProjectEdited();
        }
    }

    private void TextBoxSequence_TextChanged(object? sender, EventArgs e)
    {
        var valid = Project.TryParseSequence(textBoxSequence.Text, out var sequence);
        textBoxSequence.ForeColor = valid ? SystemColors.WindowText : Theme.Error;
        _statusError = valid ? null : SequenceError;
        UpdateStatusHint();
        if (valid && !_updatingUi)
        {
            _project.Sequence = Project.FormatSequence(sequence);
            _project.PrepareSequencePatterns();
            ProjectEdited("sequence");
        }
    }

    private void TextBoxSequence_Leave(object? sender, EventArgs e) => ShowSequenceText();

    /// <summary>Zeigt die gültige Abfolge in einheitlicher Schreibweise und verwirft ungültige Eingaben.</summary>
    private void ShowSequenceText()
    {
        _updatingUi = true;
        textBoxSequence.Text = _project.Sequence;
        _updatingUi = false;
    }

    private void StepGrid_Edited(object? sender, EventArgs e) => ProjectEdited();

    private void StepGrid_EditCompleted(object? sender, EventArgs e) => CommitHistory();

    private void ButtonClearPattern_Click(object? sender, EventArgs e)
    {
        foreach (var row in _project.ActiveSteps)
        {
            Array.Clear(row);
        }
        stepGrid.Invalidate();
        ProjectEdited();
        ShowNotice(Lng.T("Pattern geleert. Strg+Z holt es zurück."));
    }

    // ==================== Kopieren und Einfügen ====================

    /// <summary>Ein kopiertes Pattern samt Taktart.</summary>
    private sealed record PatternClip(StepLevel[][] Steps, string MeterName, int Source);

    /// <summary>Eine kopierte Zählzeit, je Spur eine Zeile.</summary>
    private sealed record BeatClip(StepLevel[][] Steps, int Source);

    /// <summary>Strg+C: die markierte Zählzeit, sonst das gezeigte Pattern.</summary>
    private void CopySelection()
    {
        if (stepGrid.SelectedBeat >= 0)
        {
            CopyBeat(stepGrid.SelectedBeat);
        }
        else
        {
            CopyPattern(_project.ActivePattern);
        }
    }

    /// <summary>Strg+V: Ein kopiertes Pattern ersetzt das gezeigte, eine kopierte Zählzeit die markierte.</summary>
    private void PasteClip()
    {
        switch (_clip)
        {
            case PatternClip pattern:
                PastePattern(_project.ActivePattern, pattern);
                break;
            case BeatClip when stepGrid.SelectedBeat >= 0:
                PasteBeat(stepGrid.SelectedBeat);
                break;
            case BeatClip:
                ShowNotice(Lng.T("Markiere zuerst die Zählzeit, in die eingefügt werden soll: Klick auf ihre Zahl über dem Raster."));
                break;
            default:
                ShowNotice(Lng.T("Noch nichts kopiert. Strg+C kopiert die markierte Zählzeit, sonst das Pattern."));
                break;
        }
    }

    private PatternClip ClipOf(int index)
    {
        var pattern = _project.Patterns[index];
        return new PatternClip([.. pattern.Steps.Select(row => (StepLevel[])row.Clone())], pattern.MeterName, index);
    }

    private void CopyPattern(int index)
    {
        _clip = ClipOf(index);
        ShowNotice(string.Format(Lng.T("Pattern {0} kopiert. Einfügen: Strg+V oder Rechtsklick auf ein Pattern."), index + 1));
    }

    /// <summary>Überschreibt ein Pattern samt Taktart und zeigt es, damit man sieht, was angekommen ist.</summary>
    private void PastePattern(int target, PatternClip clip)
    {
        var pattern = _project.Patterns[target];
        for (var track = 0; track < Project.TrackCount; track++)
        {
            Array.Copy(clip.Steps[track], pattern.Steps[track], Project.MaxStepCount);
        }
        pattern.MeterName = clip.MeterName;
        pattern.Used = true;
        ShowPattern(target);
        ProjectEdited();
        ShowNotice(string.Format(Lng.T("Pattern {0} nach Pattern {1} kopiert. Strg+Z holt den alten Inhalt zurück."), clip.Source + 1, target + 1));
    }

    private void ClearPattern(int index)
    {
        var pattern = _project.Patterns[index];
        foreach (var row in pattern.Steps)
        {
            Array.Clear(row);
        }
        pattern.Used = true;   // sonst übernähme es beim ersten Aufruf wieder den Inhalt des aktuellen Patterns
        stepGrid.Invalidate();
        ProjectEdited();
        ShowNotice(string.Format(Lng.T("Pattern {0} geleert. Strg+Z holt es zurück."), index + 1));
    }

    private void PatternMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _menuPattern = Array.IndexOf(PatternButtons, patternMenu.SourceControl as RadioButton);
        pastePatternToolStripMenuItem.Enabled = _clip is PatternClip;
        e.Cancel = _menuPattern < 0;
    }

    private void CopyPatternToolStripMenuItem_Click(object? sender, EventArgs e) => CopyPattern(_menuPattern);

    private void PastePatternToolStripMenuItem_Click(object? sender, EventArgs e)
    {
        if (_clip is PatternClip clip)
        {
            PastePattern(_menuPattern, clip);
        }
    }

    private void ClearPatternToolStripMenuItem_Click(object? sender, EventArgs e) => ClearPattern(_menuPattern);

    // Ein Pattern-Knopf lässt sich auf einen anderen ziehen. Die Maus bleibt dabei beim gezogenen Knopf,
    // über welchem Knopf sie losgelassen wird, ergibt sich aus ihrer Lage in der Gruppe.
    private void RadioPattern_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && sender is RadioButton radio)
        {
            _dragPattern = Array.IndexOf(PatternButtons, radio);
            _dragPatternStart = e.Location;
            _draggingPattern = false;
        }
    }

    private void RadioPattern_MouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragPattern < 0 || sender is not RadioButton radio)
        {
            return;
        }
        if (!radio.Capture)
        {
            EndPatternDrag(radio);   // der Zug ging verloren, etwa an ein anderes Fenster
            return;
        }

        var threshold = SystemInformation.DragSize;
        _draggingPattern |= Math.Abs(e.X - _dragPatternStart.X) > threshold.Width || Math.Abs(e.Y - _dragPatternStart.Y) > threshold.Height;
        if (_draggingPattern)
        {
            var target = PatternButtonAt(radio, e.Location);
            radio.Cursor = target >= 0 && target != _dragPattern ? Cursors.Hand : Cursors.No;
        }
    }

    private void RadioPattern_MouseUp(object? sender, MouseEventArgs e)
    {
        if (_dragPattern < 0 || sender is not RadioButton radio)
        {
            return;
        }

        var source = _dragPattern;
        var target = _draggingPattern ? PatternButtonAt(radio, e.Location) : -1;
        EndPatternDrag(radio);
        if (target >= 0 && target != source)
        {
            PastePattern(target, ClipOf(source));
        }
    }

    private void EndPatternDrag(RadioButton radio)
    {
        _dragPattern = -1;
        _draggingPattern = false;
        radio.Cursor = Cursors.Default;
    }

    private int PatternButtonAt(Control origin, Point location) =>
        Array.IndexOf(PatternButtons, groupPattern.GetChildAtPoint(groupPattern.PointToClient(origin.PointToScreen(location))) as RadioButton);

    private void StepGrid_BeatMenuRequested(object? sender, BeatEventArgs e)
    {
        _menuBeat = e.Beat;
        pasteBeatToolStripMenuItem.Enabled = _clip is BeatClip;
        beatMenu.Show(stepGrid, e.Location);
    }

    private void StepGrid_BeatCopied(object? sender, BeatEventArgs e) =>
        ShowNotice(string.Format(Lng.T("Zählzeit {0} nach Zählzeit {1} kopiert. Strg+Z holt den alten Inhalt zurück."), e.Beat + 1, e.Target + 1));

    private void CopyBeat(int beat)
    {
        _clip = new BeatClip(stepGrid.CopyBeat(beat), beat);
        ShowNotice(string.Format(Lng.T("Zählzeit {0} kopiert. Einfügen: andere Zählzeit markieren, dann Strg+V oder Rechtsklick."), beat + 1));
    }

    private void PasteBeat(int beat)
    {
        if (_clip is BeatClip clip)
        {
            stepGrid.PasteBeat(beat, clip.Steps);
            ShowNotice(string.Format(Lng.T("Zählzeit {0} nach Zählzeit {1} kopiert. Strg+Z holt den alten Inhalt zurück."), clip.Source + 1, beat + 1));
        }
    }

    private void CopyBeatToolStripMenuItem_Click(object? sender, EventArgs e) => CopyBeat(_menuBeat);

    private void PasteBeatToolStripMenuItem_Click(object? sender, EventArgs e) => PasteBeat(_menuBeat);

    private void FillBeatsToolStripMenuItem_Click(object? sender, EventArgs e)
    {
        stepGrid.FillBeats(_menuBeat);
        ShowNotice(string.Format(Lng.T("Zählzeit {0} auf alle Zählzeiten übertragen. Strg+Z holt den alten Inhalt zurück."), _menuBeat + 1));
    }

    private void ClearBeatToolStripMenuItem_Click(object? sender, EventArgs e)
    {
        stepGrid.ClearBeat(_menuBeat);
        ShowNotice(string.Format(Lng.T("Zählzeit {0} geleert. Strg+Z holt sie zurück."), _menuBeat + 1));
    }

    // ==================== Rückmeldungen ====================

    /// <summary>Zeigt eine kurze Rückmeldung in der Statuszeile, die nach einigen Sekunden wieder verschwindet.</summary>
    private void ShowNotice(string text)
    {
        _notice = text;
        noticeTimer.Stop();
        noticeTimer.Start();
        UpdateStatusHint();
    }

    private void ClearNotice()
    {
        noticeTimer.Stop();
        if (_notice is not null)
        {
            _notice = null;
            UpdateStatusHint();
        }
    }

    private void NoticeTimer_Tick(object? sender, EventArgs e) => ClearNotice();

    private RadioButton[] PatternButtons => [radioPattern1, radioPattern2, radioPattern3, radioPattern4];

    // ==================== Projektzustand ====================

    /// <param name="mergeKey">Änderungen mit gleichem Schlüssel fasst der Verlauf zusammen, wenn sie kurz aufeinander folgen.</param>
    private void ProjectEdited(string? mergeKey = null)
    {
        PublishState();
        _dirty = CurrentChanges().Count > 0;
        UpdateTitle();

        // Während eines Zugs im Raster sammelt sich alles, gespeichert wird der Stand am Ende des Zugs.
        if (!stepGrid.IsEditing)
        {
            CommitHistory(mergeKey);
        }
    }

    private void CommitHistory(string? mergeKey = null)
    {
        _history.Commit(_project, mergeKey);
        UpdateUndoMenu();
    }

    private void UpdateUndoMenu()
    {
        buttonUndo.Enabled = CanEditProject && _history.CanUndo;
        buttonRedo.Enabled = CanEditProject && _history.CanRedo;
    }

    private void ButtonUndo_Click(object? sender, EventArgs e)
    {
        if (CanEditProject && !stepGrid.IsEditing && _history.Undo(_project) is { } state)
        {
            RestoreProject(state);
        }
    }

    private void ButtonRedo_Click(object? sender, EventArgs e)
    {
        if (CanEditProject && !stepGrid.IsEditing && _history.Redo(_project) is { } state)
        {
            RestoreProject(state);
        }
    }

    /// <summary>Übernimmt einen Stand aus dem Verlauf. Die Wiedergabe läuft dabei einfach mit den neuen Daten weiter.</summary>
    private void RestoreProject(Project state)
    {
        ClearNotice();
        _project = state;
        ApplyProject();
        _dirty = CurrentChanges().Count > 0;
        UpdateTitle();
        UpdateUndoMenu();
    }

    /// <summary>Was sich gegenüber dem zuletzt geladenen oder gespeicherten Stand geändert hat.</summary>
    private List<string> CurrentChanges() => ProjectChanges.Describe(_savedProject, _project, _kit.TrackNames);

    private void PublishState()
    {
        _sequenceActive = _project.ActiveSequence.Length > 0;

        // Wiederholen hat nur Bedeutung, wenn eine Abfolge mit Inhalt eingeschaltet ist.
        checkBoxRepeat.Enabled = _sequenceActive;
        _engine.Update(CurrentState());
        UpdatePatternButtons();
    }

    /// <summary>Der Stand für die Engine: das Projekt mit dem Kit, dazu die Lautstärke des Vorzählens aus den Einstellungen.</summary>
    private EngineState CurrentState() => EngineState.From(_project, _kit) with { ClickGain = _settings.CountInVolume / 100f };

    // ==================== Als Audiodatei speichern ====================

    /// <summary>
    /// Länge und Format fragt ein eigenes Fenster ab, das auch erklärt, was in die Datei kommt.
    /// Die Länge merkt sich das Programm nur für Projekte ohne Abfolge, sonst ist ein Durchgang der Abfolge der Vorschlag.
    /// </summary>
    private void ButtonExportAudio_Click(object? sender, EventArgs e)
    {
        var name = _filePath is null ? Lng.T("Unbenannt") : Path.GetFileNameWithoutExtension(_filePath);
        using var dialog = new FrmExport(_project, _settings.ExportBars, _settings.ExportFormat, name, _settings.ExportFolder ?? _projectFolder);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var path = dialog.FilePath;
        _settings.ExportFormat = dialog.Format;
        _settings.ExportFolder = Path.GetDirectoryName(path);
        if (_project.ActiveSequence.Length == 0)
        {
            _settings.ExportBars = dialog.Bars;
        }

        try
        {
            // Gerechnet wird ohne Soundkarte, auch lange Stücke dauern nur Sekunden. Die Wiedergabe darf dabei weiterlaufen.
            Cursor = Cursors.WaitCursor;
            var result = AudioExport.Save(_project, _kit, dialog.Bars, path);
            var bars = result.Bars == 1 ? Lng.T("1 Takt") : string.Format(Lng.T("{0} Takte"), result.Bars);
            var seamless = result.IsLoop && dialog.Format != AudioExport.Mp3Extension;
            ShowNotice(string.Format(Lng.T("„{0}“ gespeichert: {1}, {2}."), Path.GetFileName(path), bars, $"{(int)result.Duration.TotalMinutes}:{result.Duration.Seconds:00}")
                + (seamless ? " " + Lng.T("Die Datei lässt sich nahtlos wiederholen.") : string.Empty));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or NotSupportedException or COMException or NAudio.MediaFoundation.MediaFoundationException)
        {
            // Etwa wenn Windows den MP3-Encoder nicht mitbringt (N-Ausgaben) oder die Datei gerade abgespielt wird.
            Dialogs.Error(this, Lng.T("Die Audiodatei konnte nicht gespeichert werden."), ex.Message);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    /// <summary>Überträgt das geladene Projekt vollständig auf Oberfläche und Engine.</summary>
    private void ApplyProject()
    {
        _updatingUi = true;
        numericTempo.Value = _project.Bpm;
        radioSwingStraight.Checked = _project.Swing == SwingFeel.Straight;
        radioSwingEighths.Checked = _project.Swing == SwingFeel.Eighths;
        radioSwingSixteenths.Checked = _project.Swing == SwingFeel.Sixteenths;
        PatternButtons[_project.ActivePattern].Checked = true;
        checkBoxSequence.Checked = _project.SequenceEnabled;
        textBoxSequence.Enabled = _project.SequenceEnabled;
        textBoxSequence.Text = _project.Sequence;
        checkBoxRepeat.Checked = _project.SequenceRepeat;
        numericCountIn.Value = _project.CountInBars;
        checkBoxTrainer.Checked = _project.TrainerEnabled;
        numericTrainerStep.Value = _project.TrainerStepBpm;
        numericTrainerBars.Value = _project.TrainerEveryBars;
        numericTrainerTarget.Value = _project.TrainerTargetBpm;
        EnableTrainerFields();
        if (_output is null)
        {
            _trainerBpm = 0;
        }
        UpdateTrainerStatus();
        _project.PrepareSequencePatterns();

        var kit = FindProjectKit();
        if (_project.KitName.Length == 0 && kit != DrumKit.Empty)
        {
            _project.KitName = kit.Name;   // ein neues Projekt merkt sich das Kit, mit dem es angelegt wurde
        }
        FillKitList(kit);
        _updatingUi = false;

        UseKit(kit);
        BindGrid();
        PublishState();
        UpdateTitle();
    }

    /// <summary>Das Kit des Projekts. Fehlt es, springt das erste aus der Auswahl ein und bleibt es, bis ein anderes Projekt offen ist.</summary>
    private DrumKit FindProjectKit()
    {
        if (_kits.Find(IsProjectKit) is { } own)
        {
            return own;
        }

        var substitute = _kits.Find(kit => string.Equals(kit.Name, _substituteKit, StringComparison.OrdinalIgnoreCase))
            ?? _kits.Find(kit => !IsHiddenKit(kit)) ?? _kits.FirstOrDefault() ?? DrumKit.Empty;
        _substituteKit = substitute.Name;
        return substitute;
    }

    private void UseKit(DrumKit kit)
    {
        var failed = kit.EnsureLoaded();
        _kit = kit;
        if (failed.Count > 0)
        {
            Dialogs.Warning(this, string.Format(Lng.T("Diese Dateien aus „{0}“ konnten nicht gelesen werden:"), kit.Name), string.Join("\n", failed));
        }
    }

    private void UpdateTitle()
    {
        var name = _filePath is null ? Lng.T("Unbenannt") : Path.GetFileNameWithoutExtension(_filePath);
        Text = $"{AppSettings.AppName} – {name}{(_dirty ? " *" : string.Empty)}";
    }

    // ==================== Kits ====================

    /// <summary>Liest die Kits beim Start ein. In die Auswahlliste kommen sie erst mit dem Projekt, siehe <see cref="FillKitList"/>.</summary>
    private void ScanKits() => _kits = DrumKit.Scan(SharedKitFolder, KitFolder);

    /// <summary>Wer zu drums4me zurückkehrt, hat vielleicht gerade im Explorer Kits kopiert oder ein Paket installiert.</summary>
    private void FrmDrums4me_Activated(object? sender, EventArgs e)
    {
        _changedKits = null;
        _kitChecks = 0;
        kitTimer.Start();
    }

    /// <summary>
    /// Übernimmt geänderte Kits erst, wenn zweimal nacheinander dasselbe zu finden war und keine Datei mehr gesperrt ist.
    /// Sonst käme ein Kit halb kopiert an.
    /// </summary>
    private void KitTimer_Tick(object? sender, EventArgs e)
    {
        // Solange du etwas auswählst, umbenennst oder im Raster ziehst, darf sich darunter nichts neu aufbauen.
        if (!NativeMethods.IsWindowEnabled(Handle) || comboKit.DroppedDown || projectBrowser.IsEditingName || stepGrid.IsEditing)
        {
            return;
        }

        List<DrumKit>? found = null;
        try
        {
            found = DrumKit.Scan(SharedKitFolder, KitFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ein Ordner verschwand mitten im Lesen, beim nächsten Mal klappt es.
        }

        if (found is not null && IsSameKits(found, _kits))
        {
            kitTimer.Stop();
        }
        else if (found is not null && _changedKits is not null && IsSameKits(found, _changedKits)
            && FindLockedKit(found) is null)
        {
            kitTimer.Stop();
            UseChangedKits(found);
        }
        else if (++_kitChecks >= MaxKitChecks)
        {
            kitTimer.Stop();
            if (found is not null && FindLockedKit(found) is { } locked)
            {
                ShowNotice(string.Format(Lng.T("Das Kit „{0}“ ist noch in einem anderen Programm geöffnet. Neue Kits erscheinen erst danach."), locked.Name));
            }
        }
        else
        {
            _changedKits = found;
        }
    }

    /// <summary>Das erste neue oder geänderte Kit, von dem eine Datei noch gesperrt ist.</summary>
    private DrumKit? FindLockedKit(List<DrumKit> found) => found.Find(kit => !_kits.Exists(kit.HasSameFiles) && !kit.IsComplete());

    private static bool IsSameKits(List<DrumKit> first, List<DrumKit> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => pair.First.HasSameFiles(pair.Second));

    /// <summary>Unveränderte Kits bleiben, wie sie sind, mit ihren geladenen Klängen. Das Projekt und eine laufende Wiedergabe stört das nicht.</summary>
    private void UseChangedKits(List<DrumKit> found)
    {
        var before = _kits;
        _changedKits = null;
        _kits = [.. found.Select(kit => before.Find(kit.HasSameFiles) ?? kit)];

        var current = FindProjectKit();
        if (_project.KitName.Length == 0 && current != DrumKit.Empty)
        {
            _project.KitName = current.Name;   // wie in ApplyProject: kein Schritt des Benutzers, also auch keine Änderung
            _savedProject.KitName = current.Name;
        }
        FillKitList(current);
        if (current != _kit)
        {
            UseKit(current);
            BindGrid();
            PublishState();
        }
        ShowKitCount();
        if (projectBrowser.Visible)
        {
            RefreshProjectBrowser(projectBrowser.SelectedPath);
        }

        var added = _kits.FindAll(kit => !before.Exists(other => IsSameName(kit, other)));
        var isLost = before.Exists(IsProjectKit) && !_kits.Exists(IsProjectKit);
        ShowNotice(isLost ? string.Format(Lng.T("Das Kit „{0}“ wurde nicht gefunden."), _project.KitName) + " " + string.Format(Lng.T("Stattdessen wird „{0}“ benutzt."), _kit.Name)
            : added.Count == 1 ? string.Format(Lng.T("Neues Kit gefunden: {0}"), added[0].Name)
            : added.Count > 1 ? string.Format(Lng.T("{0} neue Kits gefunden."), added.Count)
            : Lng.T("Kits neu eingelesen."));
    }

    private static bool IsSameName(DrumKit first, DrumKit second) => string.Equals(first.Name, second.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Die Auswahlliste zeigt nur die Kits, die du nicht ausgeblendet hast. Das Kit des Projekts steht immer darin,
    /// auch wenn es ausgeblendet ist, sonst wäre unklar, womit das Projekt gerade klingt.
    /// </summary>
    private void FillKitList(DrumKit current)
    {
        var wasUpdating = _updatingUi;
        _updatingUi = true;
        comboKit.BeginUpdate();
        comboKit.Items.Clear();
        comboKit.Items.AddRange([.. _kits.Where(kit => kit == current || !IsHiddenKit(kit))]);
        comboKit.SelectedItem = current;
        comboKit.EndUpdate();
        _updatingUi = wasUpdating;
    }

    private bool IsHiddenKit(DrumKit kit) => _settings.HiddenKits?.Contains(kit.Name, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>Die aufgeklappte Liste nennt auch den Ordner des Kits. Im geschlossenen Feld ist dafür zu wenig Platz.</summary>
    private void ComboKit_DrawItem(object? sender, DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index >= 0 && comboKit.Items[e.Index] is DrumKit kit)
        {
            var text = e.State.HasFlag(DrawItemState.ComboBoxEdit) ? kit.Name : kit.ToString();
            TextRenderer.DrawText(e.Graphics, text, e.Font ?? comboKit.Font, e.Bounds, e.ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        e.DrawFocusRectangle();
    }

    /// <summary>Auf Groß- und Kleinschreibung kommt es nicht an, denn ältere Projekte kennen Namen wie „Rnb“ statt „RnB“.</summary>
    private bool IsProjectKit(DrumKit kit) => string.Equals(kit.Name, _project.KitName, StringComparison.OrdinalIgnoreCase);

    private void RenameTrackToolStripMenuItem_Click(object? sender, EventArgs e)
    {
        var track = _menuTrack;
        using var dialog = new FrmRename(_kit.TrackNames[track], name => _kit.ValidateTrackName(track, name));
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            _kit.RenameTrack(track, dialog.NewName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialogs.Error(this, Lng.T("Die Spur konnte nicht umbenannt werden."), ex.Message);
        }
        stepGrid.Invalidate();
    }

    /// <summary>Ohne Kits erscheint gleich die Anleitung, dieselbe wie hinter „Anleitung…“ in den Einstellungen.</summary>
    private void ShowNoKitsMessage() => Dialogs.ShowKitGuide(this, KitFolder, noKitsFound: true);

    private void ButtonKitGuide_Click(object? sender, EventArgs e) => Dialogs.ShowKitGuide(this, KitFolder);

    // ==================== Dateien ====================

    private void ButtonNew_Click(object? sender, EventArgs e)
    {
        if (ConfirmDiscard())
        {
            ReplaceProject(NewProject(out var fromTemplate), fromTemplate);
            if (projectBrowser.Visible)
            {
                ShowProjectBrowser(false);
            }
        }
    }

    /// <summary>Wie in CalcTape: Die Datei ist zu, das Raster leer. Du bleibst auf der Karte „Datei“, um gleich ein anderes Projekt zu wählen.</summary>
    private void ButtonCloseProject_Click(object? sender, EventArgs e)
    {
        if (!ConfirmDiscard())
        {
            return;
        }

        var name = _filePath is null ? null : Path.GetFileNameWithoutExtension(_filePath);
        ReplaceProject(Project.CreateEmpty());

        // Eine geschlossene Datei soll beim nächsten Start nicht wieder aufgehen.
        _settings.LastFile = null;
        _settings.Save();
        if (projectBrowser.Visible)
        {
            RefreshProjectBrowser();
            FocusProjectList();
        }
        ShowNotice(name is null ? Lng.T("Projekt geschlossen, das Raster ist leer.") : string.Format(Lng.T("„{0}“ geschlossen, das Raster ist leer."), name));
    }

    /// <summary>
    /// Macht aus dem Schlagzeug einer MIDI-Datei ein neues Projekt mit dem gerade gewählten Kit. Welche Takte zu Patterns
    /// werden, wählt man im Fenster dazu. Das bisherige Projekt bleibt, bis dort „Importieren“ gedrückt ist.
    /// </summary>
    private void ButtonImportMidi_Click(object? sender, EventArgs e)
    {
        midiFileDialog.InitialDirectory = _settings.MidiFolder ?? string.Empty;
        midiFileDialog.FileName = string.Empty;
        if (midiFileDialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        _settings.MidiFolder = Path.GetDirectoryName(midiFileDialog.FileName);
        _settings.Save();

        MidiImport midi;
        try
        {
            midi = MidiImport.Read(midiFileDialog.FileName, _kit);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(this, Lng.T("Die MIDI-Datei lässt sich nicht importieren."), ex.Message);
            return;
        }

        using var dialog = new FrmMidi(midi, _kit);
        if (dialog.ShowDialog(this) != DialogResult.OK || !ConfirmDiscard())
        {
            return;
        }

        var chosen = dialog.Chosen;
        ReplaceProject(midi.CreateProject(chosen, _kit.Name));
        if (projectBrowser.Visible)
        {
            ShowProjectBrowser(false);
        }
        var patterns = chosen.Count == 1 ? Lng.T("1 Pattern") : string.Format(Lng.T("{0} Patterns"), chosen.Count);
        ShowNotice(string.Format(Lng.T("„{0}“ importiert: {1}, {2} BPM. Das Projekt ist noch nicht gespeichert."), midi.Name, patterns, midi.Bpm));
    }

    /// <summary>
    /// Ein neues Projekt: eine Kopie der Vorlage, die unter „Programmstart“ eingestellt ist, sonst das einfache Metronom.
    /// Ist die Vorlage nicht lesbar, gilt stillschweigend das Metronom.
    /// </summary>
    private Project NewProject(out bool fromTemplate)
    {
        fromTemplate = false;
        CheckNewProjectTemplate();
        if (_settings.NewProjectTemplate is { } template)
        {
            try
            {
                var project = Project.Load(template);
                project.ActivePattern = project.FirstSequencePattern ?? 0;
                fromTemplate = true;
                return project;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // wie ohne Vorlage
            }
        }
        return Project.CreateDefault();
    }

    /// <summary>
    /// Liegt die eingestellte Vorlage nicht mehr an ihrem Platz, gilt die gleichnamige aus einem anderen Ordner: Die mitgelieferten
    /// sind in Unterordner gezogen. Gibt es keine, beginnt „Neu“ wieder mit dem Metronom, und die Statuszeile sagt es.
    /// </summary>
    private void CheckNewProjectTemplate()
    {
        if (_settings.NewProjectTemplate is not { } template || File.Exists(template))
        {
            return;
        }

        var name = Path.GetFileNameWithoutExtension(template);
        _settings.NewProjectTemplate = FindTemplates().Find(path => string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        if (_settings.NewProjectTemplate is null)
        {
            ShowNotice(string.Format(Lng.T("Die Vorlage „{0}“ gibt es nicht mehr. Neue Projekte beginnen wieder mit dem Metronom."), name));
        }
    }

    /// <summary>Eine Möglichkeit in der Auswahl, womit „Neu“ beginnt. Ohne Pfad ist es das Metronom.</summary>
    private sealed record NewProjectChoice(string? Path, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>Das Metronom, dann alle installierten und eigenen Vorlagen nach Namen, ohne ihre Ordner.</summary>
    private void FillNewProjectChoices()
    {
        CheckNewProjectTemplate();
        var choices = new List<NewProjectChoice> { new(null, Lng.T("Metronom (Standard)")) };
        choices.AddRange(FindTemplates().Select(path => new NewProjectChoice(path, Path.GetFileNameWithoutExtension(path))));

        var wasUpdating = _updatingUi;
        _updatingUi = true;
        comboNewProject.Items.Clear();
        comboNewProject.Items.AddRange([.. choices]);
        comboNewProject.SelectedItem = choices.Find(choice => choice.Path is not null && string.Equals(choice.Path, _settings.NewProjectTemplate, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
        _updatingUi = wasUpdating;
    }

    /// <summary>Neu gespeicherte oder installierte Vorlagen erscheinen beim nächsten Aufklappen.</summary>
    private void ComboNewProject_DropDown(object? sender, EventArgs e) => FillNewProjectChoices();

    private void ComboNewProject_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && comboNewProject.SelectedItem is NewProjectChoice choice && choice.Path != _settings.NewProjectTemplate)
        {
            _settings.NewProjectTemplate = choice.Path;
            _settings.Save();
        }
    }

    /// <summary>Ein neues, ungespeichertes Projekt ohne Vorgeschichte. Eine laufende Wiedergabe beginnt damit von vorn.</summary>
    private void ReplaceProject(Project project, bool fromTemplate = false)
    {
        var wasPlaying = _output is not null;
        StopPlayback();
        _substituteKit = null;
        _project = project;
        _fromTemplate = fromTemplate;
        _filePath = null;
        _dirty = false;
        ApplyProject();

        // Erst nach dem Anwenden: Ein neues Projekt bekommt dabei sein Kit, und das soll nicht als Änderung gelten.
        _savedProject = _project.Snapshot();
        _history.Reset(_project);
        UpdateUndoMenu();
        if (wasPlaying)
        {
            StartPlayback();
        }
    }

    /// <summary>Größe und Lage wie beim ersten Start, mittig auf dem Bildschirm, auf dem das Fenster gerade steht.</summary>
    private void ButtonResetLayout_Click(object? sender, EventArgs e)
    {
        WindowState = FormWindowState.Normal;
        Size = _defaultSize;
        CenterToScreen();
        projectBrowser.ResetColumnWidths();
        ShowNotice(Lng.T("Fensterlayout zurückgesetzt."));
    }

    private void ButtonExit_Click(object? sender, EventArgs e) => Close();

    private void ButtonTemplates_Click(object? sender, EventArgs e) => ShowTemplatesMenu(buttonTemplates, new Point(buttonTemplates.Width, 0));

    private void ButtonStartTemplate_Click(object? sender, EventArgs e) => ShowTemplatesMenu(buttonStartTemplate, new Point(0, buttonStartTemplate.Height));

    /// <summary>Baut die Liste bei jedem Öffnen neu auf, damit neu installierte Pakete sofort erscheinen.</summary>
    private void ShowTemplatesMenu(Button button, Point location)
    {
        var menu = templatesMenu.Items;

        // Die Einträge vom letzten Mal freigeben. Das Bild gehört dem Knopf und muss erhalten bleiben.
        foreach (var old in menu.OfType<ToolStripItem>().Where(item => item != noTemplatesToolStripMenuItem).ToList())
        {
            if (old is ToolStripMenuItem oldItem)
            {
                oldItem.Click -= TemplateItem_Click;
                oldItem.Image = null;
            }
            old.Dispose();
        }
        menu.Clear();

        // Je Unterordner ein Untermenü, darunter die Vorlagen, die direkt im Vorlagenordner liegen, also vor allem die eigenen.
        var folders = FindTemplates().ToLookup(path => Path.GetRelativePath(SharedTemplateFolder, Path.GetDirectoryName(path)!));
        foreach (var folder in folders.Where(folder => folder.Key != ".").OrderBy(folder => folder.Key, StringComparer.OrdinalIgnoreCase))
        {
            var submenu = new ToolStripMenuItem(MenuText(folder.Key));
            submenu.DropDown.Font = templatesMenu.Font;
            submenu.DropDownItems.AddRange([.. folder.Select(CreateTemplateItem)]);
            menu.Add(submenu);
        }
        if (menu.Count > 0 && folders.Contains("."))
        {
            menu.Add(new ToolStripSeparator());
        }
        foreach (var path in folders["."])
        {
            var item = CreateTemplateItem(path);
            item.Image = buttonTemplates.Image;
            menu.Add(item);
        }

        if (menu.Count == 0)
        {
            menu.Add(noTemplatesToolStripMenuItem);
        }
        templatesMenu.Show(button, location);
    }

    private ToolStripMenuItem CreateTemplateItem(string path)
    {
        var item = new ToolStripMenuItem(MenuText(Path.GetFileNameWithoutExtension(path))) { Tag = path };
        item.Click += TemplateItem_Click;
        return item;
    }

    /// <summary>Ein „&“ im Dateinamen soll im Menü stehen und keine Zugriffstaste festlegen.</summary>
    private static string MenuText(string name) => name.Replace("&", "&&");

    /// <summary>Alle Vorlagen, installierte und eigene, auch aus Unterordnern, nach Namen sortiert.</summary>
    private static List<string> FindTemplates()
    {
        try
        {
            // Mit EnumerationOptions zählt nur die genaue Endung; bei dreibuchstabigen Endungen ließe die alte Windows-Regel sonst auch längere gelten.
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return Directory.Exists(SharedTemplateFolder)
                ? [.. Directory.EnumerateFiles(SharedTemplateFolder, "*" + ProjectFiles.TemplateExtension, options).OrderBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void TemplateItem_Click(object? sender, EventArgs e)
    {
        if (sender is ToolStripItem { Tag: string path } && ConfirmOpen(path))
        {
            LoadProjectFile(path);
        }
    }

    /// <summary>
    /// Legt eine Kopie des Projekts als Vorlage in den gemeinsamen Vorlagenordner, so wie es gerade ist, auch mit noch
    /// nicht gespeicherten Änderungen. Das offene Projekt behält seine Datei und gilt danach nicht als gespeichert.
    /// </summary>
    private void ButtonSaveTemplate_Click(object? sender, EventArgs e)
    {
        var suggested = _filePath is null ? Lng.T("Unbenannt") : Path.GetFileNameWithoutExtension(_filePath);
        using var dialog = new FrmTemplateName(suggested, SharedTemplateFolder);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(SharedTemplateFolder);
            _project.Save(Path.Combine(SharedTemplateFolder, dialog.TemplateName + ProjectFiles.TemplateExtension));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialogs.Error(this, Lng.T("Die Vorlage konnte nicht gespeichert werden."), ex.Message);
            return;
        }
        ShowNotice(string.Format(Lng.T("Vorlage „{0}“ gespeichert. Du findest sie unter „Vorlage öffnen“."), dialog.TemplateName));
    }

    /// <summary>
    /// Zeigt den Vorlagenordner in der Projektliste wie einen anderen Ordner. Ein Doppelklick beginnt dort ein neues
    /// Projekt; Umbenennen, Duplizieren und Löschen gehen bei eigenen Vorlagen. „Standardordner“ führt zurück.
    /// </summary>
    private void ButtonOwnTemplates_Click(object? sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SharedTemplateFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(this, Lng.T("Der Vorlagenordner ließ sich nicht anlegen."), ex.Message);
            return;
        }
        _otherFolder = SharedTemplateFolder;
        UpdateDefaultFolderButton();
        RefreshProjectBrowser();
        FocusProjectList();
    }

    /// <summary>Ein weiterer Programmstart hat eine Datei übergeben, oder null, wenn nur das Fenster nach vorn soll.</summary>
    internal void HandleExternalOpen(string? path)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        Activate();

        if (path is not null)
        {
            _pendingFile = path;
            pendingOpenTimer.Start();
        }
    }

    /// <summary>Wartet, bis kein Dialog mehr offen ist. So laufen nie zwei Rückfragen gleichzeitig.</summary>
    private void PendingOpenTimer_Tick(object? sender, EventArgs e)
    {
        if (!NativeMethods.IsWindowEnabled(Handle))
        {
            return;
        }

        pendingOpenTimer.Stop();
        var path = _pendingFile;
        _pendingFile = null;
        if (path is null || (!_dirty && string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (ConfirmOpen(path))
        {
            LoadProjectFile(path);
        }
    }

    /// <summary>Lädt ein Projekt und merkt es sich für den nächsten Start. Bei einem Fehler bleibt das bisherige Projekt erhalten.</summary>
    /// <remarks>
    /// Eine Vorlage öffnet sich wie bei Office als neues, unbenanntes Projekt mit ihrem Inhalt. Sie selbst bleibt
    /// unberührt und wird auch nicht zur „letzten Datei“.
    /// </remarks>
    private bool LoadProjectFile(string path)
    {
        var isTemplate = ProjectFiles.IsTemplate(path);
        try
        {
            _project = Project.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            var reason = ex switch
            {
                JsonException => Lng.T("Die Datei ist keine gültige drums4me-Projektdatei."),
                FileNotFoundException or DirectoryNotFoundException => Lng.T("Die Datei wurde nicht gefunden."),
                _ => ex.Message,
            };
            Dialogs.Error(this, string.Format(Lng.T("Das Projekt „{0}“ konnte nicht geöffnet werden."), Path.GetFileName(path)), reason);
            if (path == _settings.LastFile)
            {
                RememberFile(null);   // sonst käme die Meldung bei jedem Start wieder
            }
            return false;
        }

        // Eine laufende Wiedergabe beginnt mit dem neuen Projekt von vorn, sonst liefe sie mitten in dessen Abfolge weiter.
        var wasPlaying = _output is not null;
        StopPlayback();
        _substituteKit = null;

        // Geöffnet wird am Anfang, nicht bei dem Pattern, das beim Speichern zufällig zu sehen war:
        // mit Abfolge bei dem Pattern, mit dem sie beginnt, sonst bei Pattern 1.
        _project.ActivePattern = _project.FirstSequencePattern ?? 0;

        _filePath = isTemplate ? null : path;
        _fromTemplate = isTemplate;
        _dirty = false;
        if (!isTemplate)
        {
            RememberFile(path);
        }
        var missingKit = _kits.Count > 0 && _project.KitName.Length > 0 && !_kits.Exists(IsProjectKit);
        var wantedKit = _project.KitName;
        ApplyProject();
        _savedProject = _project.Snapshot();   // erst hier, denn eine Abfolge kann beim Anwenden noch Patterns vorbereiten
        _history.Reset(_project);
        UpdateUndoMenu();
        if (projectBrowser.Visible)
        {
            ShowProjectBrowser(false);
        }
        if (wasPlaying)
        {
            StartPlayback();
        }
        if (missingKit)
        {
            Dialogs.Info(this, string.Format(Lng.T("Das Kit „{0}“ wurde nicht gefunden."), wantedKit), string.Format(Lng.T("Stattdessen wird „{0}“ benutzt."), _kit.Name));
        }
        if (isTemplate)
        {
            ShowNotice(string.Format(Lng.T("Neues Projekt aus der Vorlage „{0}“. Es ist noch nicht gespeichert."), Path.GetFileNameWithoutExtension(path)));
        }
        return true;
    }

    private void RememberFile(string? path)
    {
        _settings.LastFile = path;
        _settings.Save();
    }

    private void ButtonSave_Click(object? sender, EventArgs e) => SaveProject();

    private void ButtonSaveAs_Click(object? sender, EventArgs e) => SaveProjectAs();

    private void ButtonAbout_Click(object? sender, EventArgs e) => Dialogs.ShowAbout(this);

    private void ButtonShortcuts_Click(object? sender, EventArgs e) => Dialogs.ShowShortcuts(this);

    // ==================== Karte Einstellungen ====================

    private void ButtonProjectFolder_Click(object? sender, EventArgs e)
    {
        projectFolderDialog.InitialDirectory = _projectFolder;
        if (projectFolderDialog.ShowDialog(this) == DialogResult.OK && projectFolderDialog.SelectedPath != _projectFolder)
        {
            _settings.ProjectFolder = projectFolderDialog.SelectedPath;
            ApplyProjectFolder();
            _settings.Save();
        }
    }

    /// <summary>Liest die Geräte bei jedem Aufklappen neu, damit ein gerade angestecktes Interface gleich erscheint.</summary>
    /// <summary>
    /// Ist das gewählte Gerät nicht mehr da, gilt dauerhaft wieder der Windows-Standard. Die Auswahl soll nie ein Gerät
    /// zeigen, über das gar nicht gespielt wird. Kommt das Gerät zurück, wählst du es einfach wieder aus.
    /// </summary>
    private void FillAudioDevices()
    {
        var choices = AudioDevices.List();
        var id = _settings.AudioDeviceId;
        if (!string.IsNullOrEmpty(id) && !choices.Exists(choice => choice.Id == id))
        {
            ShowNotice(string.Format(Lng.T("„{0}“ ist nicht mehr angeschlossen. drums4me spielt jetzt über den Windows-Standard."), _settings.AudioDeviceName));
            _settings.AudioDeviceId = null;
            _settings.AudioDeviceName = null;
            _settings.Save();
            id = null;
        }

        _updatingUi = true;
        comboAudioDevice.Items.Clear();
        comboAudioDevice.Items.AddRange([.. choices]);
        comboAudioDevice.SelectedItem = choices.Find(choice => choice.Id == (string.IsNullOrEmpty(id) ? null : id)) ?? choices[0];
        _updatingUi = false;
    }

    private void ComboAudioDevice_DropDown(object? sender, EventArgs e) => FillAudioDevices();

    private void ComboAudioDevice_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_updatingUi || comboAudioDevice.SelectedItem is not AudioDeviceChoice choice || choice.Id == _settings.AudioDeviceId)
        {
            return;
        }

        _settings.AudioDeviceId = choice.Id;
        _settings.AudioDeviceName = choice.Id is null ? null : choice.Name;
        _settings.Save();

        // Eine laufende Wiedergabe wechselt sofort auf das neue Gerät.
        StopPreview();
        if (_output is not null)
        {
            StopPlayback();
            StartPlayback();
        }
    }

    private void ShowColorMode()
    {
        _updatingUi = true;
        radioSystem.Checked = _settings.ColorMode == SystemColorMode.System;
        radioLight.Checked = _settings.ColorMode == SystemColorMode.Classic;
        radioDark.Checked = _settings.ColorMode == SystemColorMode.Dark;
        _updatingUi = false;
    }

    private void RadioColorMode_CheckedChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && sender is RadioButton { Checked: true })
        {
            _settings.ColorMode = radioDark.Checked ? SystemColorMode.Dark : radioLight.Checked ? SystemColorMode.Classic : SystemColorMode.System;
            _settings.Save();
            if (_settings.ColorMode != _startColorMode)
            {
                OfferRestart(Lng.T("Die neue Darstellung gilt ab dem nächsten Start."));
            }
        }
    }

    private void ShowLanguage()
    {
        _updatingUi = true;
        radioGerman.Checked = _settings.Language != "en";
        radioEnglish.Checked = _settings.Language == "en";
        _updatingUi = false;
    }

    private void RadioLanguage_CheckedChanged(object? sender, EventArgs e)
    {
        if (!_updatingUi && sender is RadioButton { Checked: true })
        {
            _settings.Language = radioEnglish.Checked ? "en" : "de";
            _settings.Save();
            if (_settings.Language != Lng.CultureCode)
            {
                // Die Meldung erscheint in der gewählten Sprache, denn die soll man ja lesen können.
                OfferRestart(_settings.Language == "en"
                    ? "The new language takes effect the next time drums4me starts."
                    : "Die neue Sprache gilt ab dem nächsten Start.", _settings.Language);
            }
        }
    }

    /// <summary>
    /// Bietet an, das Programm gleich neu zu starten. Gibt es ungespeicherte Änderungen, fragt das Schließen wie gewohnt nach;
    /// bricht man dort ab, bleibt alles, wie es ist. Das offene Projekt wird nach dem Neustart wieder geöffnet.
    /// </summary>
    private void OfferRestart(string reason, string? language = null)
    {
        if (!Dialogs.AskRestart(this, reason, language))
        {
            return;
        }

        RestartRequested = true;
        Close();
        if (!IsDisposed && Visible)
        {
            RestartRequested = false;   // Schließen abgebrochen
        }
    }

    private void ButtonOwnKits_Click(object? sender, EventArgs e)
    {
        Directory.CreateDirectory(KitFolder);
        Process.Start(new ProcessStartInfo(KitFolder) { UseShellExecute = true });
    }

    private void ButtonInstalledKits_Click(object? sender, EventArgs e)
    {
        if (Directory.Exists(SharedKitFolder))
        {
            Process.Start(new ProcessStartInfo(SharedKitFolder) { UseShellExecute = true });
        }
        else
        {
            Dialogs.Info(this, Lng.T("Es ist noch kein Kit-Paket installiert."), Lng.T("Nach der Installation eines Pakets liegen die Kits hier:") + "\n" + SharedKitFolder);
        }
    }

    /// <summary>Die Zahl der Kits steht in der Statuszeile, sobald die Maus auf „Kits verwalten…“ zeigt.</summary>
    private void ShowKitCount()
    {
        var shown = _kits.Count(kit => !IsHiddenKit(kit));
        var found = _kits.Count switch
        {
            0 => Lng.T("Keine Kits gefunden."),
            1 => Lng.T("1 Kit gefunden."),
            _ => shown == _kits.Count ? string.Format(Lng.T("{0} Kits gefunden, alle in der Auswahl."), _kits.Count) : string.Format(Lng.T("{0} Kits gefunden, {1} davon in der Auswahl."), _kits.Count, shown),
        };
        buttonSelectKits.AccessibleDescription = Lng.T("Legt fest, welche Kits in der Auswahl auf der Karte „Start“ erscheinen.") + " " + found;
        toolTip.SetToolTip(buttonSelectKits, found);
    }

    /// <summary>Kits, die gerade nicht installiert sind, bleiben ausgeblendet, falls sie wiederkommen.</summary>
    private void ButtonSelectKits_Click(object? sender, EventArgs e)
    {
        using var dialog = new FrmKits { OwnKitFolder = KitFolder };
        dialog.Fill(_kits, _settings.HiddenKits ?? []);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var known = new HashSet<string>(_kits.Select(kit => kit.Name), StringComparer.OrdinalIgnoreCase);
        _settings.HiddenKits = [.. (_settings.HiddenKits ?? []).Where(name => !known.Contains(name)), .. dialog.HiddenKits];
        _settings.Save();
        FillKitList(_kit);
        ShowKitCount();
    }

    /// <summary>Stellt den Projektordner ein. Ist der gewählte Ordner nicht erreichbar, gilt vorerst der Standardordner.</summary>
    private void ApplyProjectFolder()
    {
        _projectFolder = string.IsNullOrWhiteSpace(_settings.ProjectFolder) ? DefaultProjectFolder : _settings.ProjectFolder;
        try
        {
            Directory.CreateDirectory(_projectFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _projectFolder = DefaultProjectFolder;
            Directory.CreateDirectory(_projectFolder);
        }

        _otherFolder = null;
        UpdateDefaultFolderButton();
        saveFileDialog.InitialDirectory = _projectFolder;
        textBoxProjectFolder.Text = _projectFolder;
        toolTip.SetToolTip(textBoxProjectFolder, _projectFolder);   // das Feld ist schmal, ein langer Pfad passt nicht hinein
    }

    private bool SaveProject() => _filePath is null ? SaveProjectAs() : WriteProject(_filePath);

    private bool SaveProjectAs()
    {
        saveFileDialog.FileName = _filePath is null ? Lng.T("Unbenannt") : Path.GetFileName(_filePath);
        return saveFileDialog.ShowDialog(this) == DialogResult.OK && WriteProject(saveFileDialog.FileName);
    }

    private bool WriteProject(string path)
    {
        try
        {
            _project.Save(path);
            _savedProject = _project.Snapshot();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(this, Lng.T("Das Projekt konnte nicht gespeichert werden."), ex.Message);
            return false;
        }

        _filePath = path;
        _dirty = false;
        RememberFile(path);
        UpdateTitle();
        if (projectBrowser.Visible)
        {
            RefreshProjectBrowser();
        }
        return true;
    }

    /// <summary>
    /// Wer von Vorlage zu Vorlage wechselt, soll nicht jedes Mal wegen eines geänderten Tempos gefragt werden. Gefragt wird
    /// erst, wenn am Inhalt etwas verloren ginge, und immer vor dem Öffnen eines gespeicherten Projekts.
    /// </summary>
    private bool ConfirmOpen(string path) =>
        (_fromTemplate && _filePath is null && ProjectFiles.IsTemplate(path) && !ProjectChanges.AffectContent(_savedProject, _project)) || ConfirmDiscard();

    /// <summary>Fragt bei ungespeicherten Änderungen nach. Liefert true, wenn es weitergehen darf.</summary>
    private bool ConfirmDiscard()
    {
        if (!_dirty)
        {
            return true;
        }

        var name = _filePath is null ? Lng.T("Unbenannt") : Path.GetFileNameWithoutExtension(_filePath);
        return Dialogs.AskSaveChanges(this, name, CurrentChanges()) switch
        {
            DialogResult.Yes => SaveProject(),
            DialogResult.No => true,
            _ => false,
        };
    }
}
