using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Aga.Controls.Tree;
using Aga.Controls.Tree.NodeControls;
using OpenHardwareMonitor.Hardware;
using OpenHardwareMonitor.Hardware.Storage;
using OpenHardwareMonitor.Utilities;
using OpenHardwareMonitor.WMI;
using Logger = OpenHardwareMonitor.Utilities.Logger;

namespace OpenHardwareMonitor.UI;

internal sealed partial class MainForm : Form
{
    private readonly UserOption _autoStart;
    private readonly UserOption _autoUpdate;
    private readonly Computer _computer;
    private readonly SensorGadget _gadget;
    private readonly Logger _logger;
    private readonly UserRadioGroup _loggingInterval;
    private readonly UserRadioGroup _updateInterval;
    private readonly UserOption _throttleAtaUpdate;
    private readonly UserOption _logSensors;
    private readonly UserOption _minimizeOnClose;
    private readonly UserOption _minimizeToTray;
    private readonly UserOption _readBatterySensors;
    private readonly UserOption _readCpuSensors;
    private readonly UserOption _readFanControllersSensors;
    private readonly UserOption _readGpuSensors;
    private readonly UserOption _readHddSensors;
    private readonly UserOption _readMainboardSensors;
    private readonly UserOption _readNicSensors;
    private readonly UserOption _readPsuSensors;
    private readonly UserOption _readRamSensors;
    private readonly Node _root;
    private readonly UserOption _runWebServer;
    private readonly UserRadioGroup _sensorValuesTimeWindow;
    private TimeSpan _sensorTimeWindow = TimeSpan.FromMinutes(10);
    private readonly PersistentSettings _settings;
    private readonly UserOption _showGadget;
    private readonly UserOption _hideMenu;
    private readonly StartupManager _startupManager = new();
    private readonly SystemTray _systemTray;
    private readonly UpdateVisitor _updateVisitor = new();
    private readonly WmiProvider _wmiProvider;

    private readonly PlotPanel _plotPanel;
    private readonly UserRadioGroup _strokeThickness;
    private Form _plotForm;
    private UserRadioGroup _plotLocation;
    private UserOption _showPlot;
    private IDictionary<ISensor, Color> _sensorPlotColors = new Dictionary<ISensor, Color>();
    private double _plotStrokeThickness = 2;
    private int _plotPanelSize;
    private bool _plotLayoutReady;

    private int _delayCount;
    private bool _selectionDragging;
    private bool _resetting;
    private DateTime _lastPowerResetTime;
    private DateTime _nextUpdateCheckTime;

    private const string CustomSensorColumnWidthSetting = "treeView.Columns.Sensor.CustomWidth";
    private readonly UserOption _fitColumns;
    private volatile bool _sensorColumnContentChanged = true;
    private int _sensorColumnContentWidth;
    private int _customSensorColumnWidth; // 0 = fit to the content
    private int _sensorColumnWidth;

    public MainForm()
    {
        InitializeComponent();

        _settings = new PersistentSettings();
        _settings.Load();

        _customSensorColumnWidth = _settings.GetValue(CustomSensorColumnWidthSetting, 0);
        _fitColumns = new UserOption("fitColumnsMenuItem", false, fitColumnsMenuItem, _settings);

        _plotPanel = new PlotPanel(_settings) { Font = SystemFonts.MessageBoxFont, Dock = DockStyle.Fill };
        _strokeThickness = new UserRadioGroup("plotStroke", 1, [strokeThickness1ptMenuItem, strokeThickness2ptMenuItem, strokeThickness3ptMenuItem, strokeThickness4ptMenuItem], _settings);
        _strokeThickness.Changed += (_, _) =>
        {
            _plotStrokeThickness = _strokeThickness.Value + 1;
            _plotPanel.UpdateStrokeThickness(_plotStrokeThickness);
        };
        _plotStrokeThickness = _strokeThickness.Value + 1;

        MinimumSize = new Size(300, 200);
        Text = Updater.ApplicationTitle;
#if DEBUG
        Text += " (DEBUG)";
#endif
        Icon = Icon.ExtractAssociatedIcon(Updater.CurrentFileLocation);
        portableModeMenuItem.Checked = _settings.IsPortable;

        // make sure the buffers used for double buffering are not disposed
        // after each draw call
        BufferedGraphicsManager.Current.MaximumBuffer = Screen.PrimaryScreen.Bounds.Size;

        // set the DockStyle here, to avoid conflicts with the MainMenu
        Font = SystemFonts.MessageBoxFont;
        treeView.Font = SystemFonts.MessageBoxFont;
        treeView.KeyDown += TreeView_KeyDown;

        // Set the bounds immediately, so that our child components can be
        // properly placed.
        Bounds = new Rectangle
        {
            X = _settings.GetValue("mainForm.Location.X", Location.X),
            Y = _settings.GetValue("mainForm.Location.Y", Location.Y),
            Width = _settings.GetValue("mainForm.Width", 470),
            Height = _settings.GetValue("mainForm.Height", 640)
        };

        nodeTextBoxText.DrawText += NodeTextBoxText_DrawText;
        nodeTextBoxValue.DrawText += NodeTextBoxText_DrawText;
        nodeTextBoxMin.DrawText += NodeTextBoxText_DrawText;
        nodeTextBoxMax.DrawText += NodeTextBoxText_DrawText;
        nodeTextBoxText.EditorShowing += NodeTextBoxText_EditorShowing;
        nodeCheckBox.IsVisibleValueNeeded += NodeCheckBox_IsVisibleValueNeeded;

        for (int i = 1; i < treeView.Columns.Count; i++)
        {
            TreeColumn column = treeView.Columns[i];
            column.Width = Math.Max(20, Math.Min(400, _settings.GetValue("treeView.Columns." + column.Header + ".Width", column.Width)));
        }

        foreach (TreeColumn column in treeView.Columns)
            column.WidthChanged += delegate { FillWithNextColumn(column); };
        treeView.ColumnWidthChanged += TreeView_ColumnWidthChanged;
        _fitColumns.Changed += delegate { FitSensorColumn(); };
        nodeTextBoxText.ChangesApplied += delegate { _sensorColumnContentChanged = true; };

        TreeModel treeModel = new();
        _root = new Node(Environment.MachineName) { Image = EmbeddedResources.GetImage("computer.png") };

        treeModel.Nodes.Add(_root);
        treeView.Model = treeModel;
        treeModel.StructureChanged += TreeModel_NodesRebuilt;
        treeModel.NodesInserted += TreeModel_NodesRebuilt;
        treeModel.NodesRemoved += delegate { _sensorColumnContentChanged = true; };
        treeView.DrawControl += (_, args) =>
        {
            // if (args.Node.IsSelected)
            //     return;
            if (args.Node.Tag is SensorNode sensorNode && sensorNode.PenColor.HasValue)
                args.TextColor = sensorNode.PenColor.Value;
        };

        _computer = new Computer(_settings);

        _systemTray = new SystemTray(_computer, _settings);
        _systemTray.HideShowCommand += HideShowClick;
        _systemTray.ExitCommand += CloseApplication;

        if (OSHelper.IsUnix)
        {
            // Unix
            treeView.RowHeight = Math.Max(treeView.RowHeight, 18);
            treeView.BorderStyle = BorderStyle.Fixed3D;
            gadgetMenuItem.Visible = false;
            minCloseMenuItem.Visible = false;
            minTrayMenuItem.Visible = false;
            startMinMenuItem.Visible = false;
        }
        else
        {
            // Windows
            treeView.RowHeight = Math.Max(treeView.Font.Height + 1, 18);
            _gadget = new SensorGadget(_computer, _settings);
            _gadget.HideShowCommand += HideShowClick;
            _wmiProvider = new WmiProvider(_computer);
        }

        treeView.ShowNodeToolTips = true;
        NodeToolTipProvider tooltipProvider = new();
        nodeTextBoxText.ToolTipProvider = tooltipProvider;
        nodeTextBoxValue.ToolTipProvider = tooltipProvider;
        _logger = new Logger(_computer);
        var saved = _settings.GetValue("logger.fileRotation", 0); // 0 = PerSession, 1 = Daily.
        _logger.FileRotationMethod = (LoggerFileRotation)Math.Max(0, Math.Min(saved, 1));
        perSessionFileRotationMenuItem.Checked = _logger.FileRotationMethod == LoggerFileRotation.PerSession;
        dailyFileRotationMenuItem.Checked = _logger.FileRotationMethod == LoggerFileRotation.Daily;
        var savedLogPath = _settings.GetValue("logger.filePath", string.Empty);
        if (!string.IsNullOrEmpty(savedLogPath) && Directory.Exists(savedLogPath))
            _logger.LogFilePath = savedLogPath;

        _computer.HardwareAdded += HardwareAdded;
        _computer.HardwareRemoved += HardwareRemoved;
        _computer.Open(_settings.IsPortable);

        backgroundUpdater.DoWork += BackgroundUpdater_DoWork;
        timer.Enabled = true;

        UserOption showHiddenSensors = new("hiddenMenuItem", false, hiddenMenuItem, _settings);
        showHiddenSensors.Changed += delegate { treeModel.ForceVisible = showHiddenSensors.Value; };

        UserOption showValue = new("valueMenuItem", true, valueMenuItem, _settings);
        showValue.Changed += delegate {
            treeView.Columns[1].IsVisible = showValue.Value;
            UpdateSensorColumnWidth();
        };

        UserOption showMin = new("minMenuItem", false, minMenuItem, _settings);
        showMin.Changed += delegate {
            treeView.Columns[2].IsVisible = showMin.Value;
            UpdateSensorColumnWidth();
        };

        UserOption showMax = new("maxMenuItem", true, maxMenuItem, _settings);
        showMax.Changed += delegate {
            treeView.Columns[3].IsVisible = showMax.Value;
            UpdateSensorColumnWidth();
        };

        var _ = new UserOption("startMinMenuItem", false, startMinMenuItem, _settings);
        _minimizeToTray = new UserOption("minTrayMenuItem", true, minTrayMenuItem, _settings);
        _minimizeToTray.Changed += delegate { _systemTray.IsMainIconEnabled = _minimizeToTray.Value; };

        _minimizeOnClose = new UserOption("minCloseMenuItem", false, minCloseMenuItem, _settings);

        _autoUpdate = new UserOption("autoUpdateAppMenuItem", false, autoUpdateAppMenuItem, _settings);
        _autoUpdate.Changed += delegate {
            _nextUpdateCheckTime = _autoUpdate.Value ? DateTime.Now.AddSeconds(3) : DateTime.MinValue;
        };

        _autoStart = new UserOption(null, _startupManager.Startup, startupMenuItem, _settings);
        _autoStart.Changed += delegate
        {
            try
            {
                _startupManager.Startup = _autoStart.Value;
            }
            catch (InvalidOperationException)
            {
                MessageBox.Show("Updating the auto-startup option failed.",
                                "Error",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);

                _autoStart.Value = _startupManager.Startup;
            }
        };

        if (OSHelper.IsAdministrator())
        {
            _readMainboardSensors = new UserOption("mainboardMenuItem", true, mainboardMenuItem, _settings);
            _readMainboardSensors.Changed += delegate { _computer.IsMotherboardEnabled = _readMainboardSensors.Value; };

            _readCpuSensors = new UserOption("cpuMenuItem", true, cpuMenuItem, _settings);
            _readCpuSensors.Changed += delegate { _computer.IsCpuEnabled = _readCpuSensors.Value; };

            _readFanControllersSensors = new UserOption("fanControllerMenuItem", false, fanControllerMenuItem, _settings);
            _readFanControllersSensors.Changed += delegate { _computer.IsControllerEnabled = _readFanControllersSensors.Value; };

            _readHddSensors = new UserOption("hddMenuItem", false, hddMenuItem, _settings);
            _readHddSensors.Changed += delegate { _computer.IsStorageEnabled = _readHddSensors.Value; };
        }
        else
        {
            mainboardMenuItem.Enabled = false;
            cpuMenuItem.Enabled = false;
            fanControllerMenuItem.Enabled = false;
            hddMenuItem.Enabled = false;
        }

        _readRamSensors = new UserOption("ramMenuItem", true, ramMenuItem, _settings);
        _readRamSensors.Changed += delegate { _computer.IsMemoryEnabled = _readRamSensors.Value; };

        _readGpuSensors = new UserOption("gpuMenuItem", false, gpuMenuItem, _settings);
        _readGpuSensors.Changed += delegate { _computer.IsGpuEnabled = _readGpuSensors.Value; };

        _readNicSensors = new UserOption("nicMenuItem", false, nicMenuItem, _settings);
        _readNicSensors.Changed += delegate { _computer.IsNetworkEnabled = _readNicSensors.Value; };

        _readPsuSensors = new UserOption("psuMenuItem", false, psuMenuItem, _settings);
        _readPsuSensors.Changed += delegate { _computer.IsPsuEnabled = _readPsuSensors.Value; };

        _readBatterySensors = new UserOption("batteryMenuItem", true, batteryMenuItem, _settings);
        _readBatterySensors.Changed += delegate { _computer.IsBatteryEnabled = _readBatterySensors.Value; };

        _showGadget = new UserOption("gadgetMenuItem", false, gadgetMenuItem, _settings);

        // Prevent Menu From Closing When UnClicking Hardware Items
        menuItemFileHardware.DropDown.Closing += StopFileHardwareMenuFromClosing;

        _showGadget.Changed += delegate
        {
            if (_gadget != null)
                _gadget.Visible = _showGadget.Value;
        };

        _hideMenu = new UserOption("hideMenuMenuItem", false, hideMenuMenuItem, _settings);
        _hideMenu.Changed += delegate
        {
            mainMenu.Visible = !_hideMenu.Value;
        };
        mainMenu.LostFocus += (_, _) => { if (_hideMenu.Value) mainMenu.Visible = false; };
        KeyPreview = true;

        UnitManager.IsFahrenheitUsed = _settings.GetValue("TemperatureInFahrenheit", UnitManager.IsFahrenheitUsed);
        fahrenheitMenuItem.Checked = UnitManager.IsFahrenheitUsed;
        celsiusMenuItem.Checked= !fahrenheitMenuItem.Checked;

        Server = new HttpServer(_root,
                                _computer,
                                _settings.GetValue("listenerIp", "?"),
                                _settings.GetValue("listenerPort", 8085),
                                _settings.GetValue("authenticationEnabled", false),
                                _settings.GetValue("authenticationUserName", ""),
                                _settings.GetValue("authenticationPassword", ""));

        if (Server.PlatformNotSupported)
        {
            webMenuItemSeparator.Visible = false;
            webMenuItem.Visible = false;
        }

        _runWebServer = new UserOption("runWebServerMenuItem", false, runWebServerMenuItem, _settings);
        _runWebServer.Changed += delegate
        {
            if (_runWebServer.Value)
                Server.StartHttpListener();
            else
                Server.StopHttpListener();
        };

        openWebServerMenuItem.Click += (_, _) => {
            System.Diagnostics.Process.Start("http://localhost:" + Server.ListenerPort);
        };

        authWebServerMenuItem.Checked = _settings.GetValue("authenticationEnabled", false);

        _logSensors = new UserOption("logSensorsMenuItem", false, logSensorsMenuItem, _settings);

        _loggingInterval = new UserRadioGroup("loggingInterval",
                                              0,
                                              [
                                                  log1sMenuItem,
                                                  log2sMenuItem,
                                                  log5sMenuItem,
                                                  log10sMenuItem,
                                                  log30sMenuItem,
                                                  log1minMenuItem,
                                                  log2minMenuItem,
                                                  log5minMenuItem,
                                                  log10minMenuItem,
                                                  log30minMenuItem,
                                                  log1hMenuItem,
                                                  log2hMenuItem,
                                                  log6hMenuItem
                                              ],
                                              _settings);

        _loggingInterval.Changed += (_, _) =>
        {
            _logger.LoggingInterval = _loggingInterval.Value switch
            {
                0 => new TimeSpan(0, 0, 1),
                1 => new TimeSpan(0, 0, 2),
                2 => new TimeSpan(0, 0, 5),
                3 => new TimeSpan(0, 0, 10),
                4 => new TimeSpan(0, 0, 30),
                5 => new TimeSpan(0, 1, 0),
                6 => new TimeSpan(0, 2, 0),
                7 => new TimeSpan(0, 5, 0),
                8 => new TimeSpan(0, 10, 0),
                9 => new TimeSpan(0, 30, 0),
                10 => new TimeSpan(1, 0, 0),
                11 => new TimeSpan(2, 0, 0),
                _ => new TimeSpan(6, 0, 0),
            };
        };

        _updateInterval = new UserRadioGroup("updateIntervalMenuItem",
                                             2,
                                             [
                                                 updateInterval250msMenuItem,
                                                 updateInterval500msMenuItem,
                                                 updateInterval1sMenuItem,
                                                 updateInterval2sMenuItem,
                                                 updateInterval5sMenuItem,
                                                 updateInterval10sMenuItem
                                             ],
                                             _settings);

        _updateInterval.Changed += (_, _) =>
        {
            timer.Interval = _updateInterval.Value switch
            {
                0 => 250,
                1 => 500,
                2 => 1000,
                3 => 2000,
                4 => 5000,
                _ => 10000,
            };
        };

        _throttleAtaUpdate = new UserOption("throttleAtaUpdateMenuItem", false, throttleAtaUpdateMenuItem, _settings);
        _throttleAtaUpdate.Changed += (_, _) =>
        {
            switch (_throttleAtaUpdate.Value)
            {
                case true:
                    AtaStorage.ThrottleInterval = TimeSpan.FromSeconds(30);
                    break;

                case false:
                    AtaStorage.ThrottleInterval = TimeSpan.Zero;
                    break;
            }
        };

        _sensorValuesTimeWindow = new UserRadioGroup("sensorValuesTimeWindow",
                                                     4,
                                                     [
                                                         timeWindow30sMenuItem,
                                                         timeWindow1minMenuItem,
                                                         timeWindow2minMenuItem,
                                                         timeWindow5minMenuItem,
                                                         timeWindow10minMenuItem,
                                                         timeWindow30minMenuItem,
                                                         timeWindow1hMenuItem,
                                                         timeWindow2hMenuItem,
                                                         timeWindow6hMenuItem,
                                                         timeWindow12hMenuItem,
                                                         timeWindow24hMenuItem
                                                     ],
                                                     _settings);

        perSessionFileRotationMenuItem.Checked = _logger.FileRotationMethod == LoggerFileRotation.PerSession;
        dailyFileRotationMenuItem.Checked = _logger.FileRotationMethod == LoggerFileRotation.Daily;

        _sensorValuesTimeWindow.Changed += (_, _) =>
        {
            TimeSpan timeWindow = _sensorValuesTimeWindow.Value switch
            {
                0 => new TimeSpan(0, 0, 30),
                1 => new TimeSpan(0, 1, 0),
                2 => new TimeSpan(0, 2, 0),
                3 => new TimeSpan(0, 5, 0),
                4 => new TimeSpan(0, 10, 0),
                5 => new TimeSpan(0, 30, 0),
                6 => new TimeSpan(1, 0, 0),
                7 => new TimeSpan(2, 0, 0),
                8 => new TimeSpan(6, 0, 0),
                9 => new TimeSpan(12, 0, 0),
                10 => new TimeSpan(24, 0, 0),
                _ => TimeSpan.Zero,
            };
            _sensorTimeWindow = timeWindow;
            _computer.Accept(new SensorVisitor(delegate(ISensor s) { s.ValuesTimeWindow = timeWindow; }));
        };

        InitializeTheme();
        InitializeSplitter();
        InitializePlotForm();
        Theme.OnCurrentChanged += () => PlotSelectionChanged(null, EventArgs.Empty);

        startupMenuItem.Visible = _startupManager.IsAvailable;

        if (startMinMenuItem.Checked)
        {
            if (!minTrayMenuItem.Checked)
            {
                WindowState = FormWindowState.Minimized;
                Show();
            }
            else
            {
                Timer_Tick(null, EventArgs.Empty);
            }
        }
        else
        {
            Show();
        }

        Updater.Subscribe(
            (message, isError) => {
                if (InvokeRequired)
                    Invoke(new Action(() => MessageBox.Show(message, Updater.ApplicationName, MessageBoxButtons.OK, isError ? MessageBoxIcon.Warning : MessageBoxIcon.Information)));
                else
                    MessageBox.Show(message, Updater.ApplicationName, MessageBoxButtons.OK, isError ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            },
            message => InvokeRequired
                ? (bool)Invoke(new Func<bool>(() => MessageBox.Show(this, message, Updater.ApplicationName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK))
                : MessageBox.Show(this, message, Updater.ApplicationName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK,
            () => CloseApplication(null, EventArgs.Empty)
        );
        FormClosed += CloseApplication;
        // Make sure the settings are saved when the user logs off
        Microsoft.Win32.SystemEvents.SessionEnded += (_, _) => CloseApplication(null, EventArgs.Empty);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_hideMenu.Value)
        {
            if ((keyData & Keys.KeyCode) == Keys.Menu && (keyData & Keys.Modifiers) == Keys.Alt)
            {
                // bit 30 of lParam is set for auto-repeated key presses while Alt is held down
                if (((long)msg.LParam & 0x40000000) == 0)
                    _altPressedAlone = true;
                return true;
            }

            _altPressedAlone = false;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool _altPressedAlone;

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!_altPressedAlone || e.KeyCode != Keys.Menu)
            return;

        _altPressedAlone = false;
        if (!_hideMenu.Value)
            return;

        mainMenu.Visible = !mainMenu.Visible;
        mainMenu.Focus();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        _altPressedAlone = false;
        base.OnDeactivate(e);
    }

    private void StopFileHardwareMenuFromClosing(object sender, ToolStripDropDownClosingEventArgs e)
    {
        if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked)
        {
            e.Cancel = true;
        }
    }

    public bool AuthWebServerMenuItemChecked
    {
        get { return authWebServerMenuItem.Checked; }
        set { authWebServerMenuItem.Checked = value; }
    }

    public HttpServer Server { get; }

    private void BackgroundUpdater_DoWork(object sender, DoWorkEventArgs e)
    {
        _computer.Accept(_updateVisitor);

        if (_logSensors != null && _logSensors.Value && _delayCount >= 4)
            _logger.Log();

        if (_delayCount < 4)
            _delayCount++;
    }

    private void InitializeTheme()
    {
        ToolStripRadioButtonMenuItem.DisplayAsCheckboxes = true;
        // the menu under a standard title (no title drawn by the program) is drawn by the manager renderer
        ToolStripManager.Renderer = new ThemedToolStripRenderer();
        ThemedWindowTitle.Attach(this, mainMenu, WindowTitleStyle.ThemeColors);
        treeContextMenu.Renderer = new ThemedToolStripRenderer();
        ThemedVScrollIndicator.AddToControl(treeView);
        ThemedHScrollIndicator.AddToControl(treeView);
        TreeViewAdvThemeExtender.SubscribeToThemes();

        //themeMenuItem.MenuItems.Clear();
        var currentItem = CustomTheme.FillThemesMenu((title, theme, onClick) => {
            if (theme == null && onClick == null)
            {
                themeMenuItem.DropDownItems.Add(title);
                return null;
            }
            var item = new ToolStripRadioButtonMenuItem(title, null, onClick);
            themeMenuItem.DropDownItems.Add(item);
            return item;
        }, () => {
            _settings.SetValue("theme", Theme.IsAutoThemeEnabled ? "auto" : Theme.Current.Id);
        }, _settings.GetValue("theme", "auto"), "OpenHardwareMonitor.Resources.themes");
        currentItem?.PerformClick();
        Theme.Current.Apply(this);
    }

    private void InsertSorted(IList<Node> nodes, HardwareNode node)
    {
        int i = 0;
        while (i < nodes.Count && nodes[i] is HardwareNode hNode && hNode.Hardware.HardwareType <= node.Hardware.HardwareType)
            i++;
        nodes.Insert(i, node);
    }

    private void InitializeSplitter()
    {
        splitContainer.SplitterDistance = Math.Max(splitContainer.Panel1MinSize, _settings.GetValue("splitContainer.SplitterDistance", 400));
        splitContainer.SplitterMoved += delegate { _settings.SetValue("splitContainer.SplitterDistance", splitContainer.SplitterDistance); };
    }

    private void InitializePlotForm()
    {
        _plotForm = new Form { FormBorderStyle = FormBorderStyle.SizableToolWindow, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Text = "Plot" };
        AddOwnedForm(_plotForm);
        _plotForm.Bounds = new Rectangle
        {
            X = _settings.GetValue("plotForm.Location.X", -100000),
            Y = _settings.GetValue("plotForm.Location.Y", 100),
            Width = _settings.GetValue("plotForm.Width", 600),
            Height = _settings.GetValue("plotForm.Height", 400)
        };

        _showPlot = new UserOption("plotMenuItem", false, plotMenuItem, _settings);
        _plotLocation = new UserRadioGroup("plotLocation", 0, [plotWindowMenuItem, plotBottomMenuItem, plotRightMenuItem], _settings);

        _showPlot.Changed += delegate
        {
            if (_plotLocation.Value == 0)
            {
                if (_showPlot.Value && Visible)
                {
                    Theme.Current.Apply(_plotForm);
                    _plotForm.Show();
                }
                else
                    _plotForm.Hide();
            }
            else
            {
                TogglePlotPanel(_showPlot.Value);
            }

            treeView.Invalidate();
        };

        _plotLocation.Changed += delegate
        {
            switch (_plotLocation.Value)
            {
                case 0:
                    TogglePlotPanel(false);
                    splitContainer.Panel2.Controls.Clear();
                    splitContainer.Panel2Collapsed = true;
                    _plotForm.Controls.Add(_plotPanel);
                    if (_showPlot.Value && Visible)
                        _plotForm.Show();
                    break;
                case 1:
                case 2:
                    _plotForm.Controls.Clear();
                    _plotForm.Hide();
                    TogglePlotPanel(false);
                    Orientation orientation = _plotLocation.Value == 1 ? Orientation.Horizontal : Orientation.Vertical;
                    if (splitContainer.Orientation != orientation)
                    {
                        splitContainer.Orientation = orientation;
                        _plotPanelSize = 0;
                    }

                    splitContainer.Panel2.Controls.Add(_plotPanel);
                    TogglePlotPanel(_showPlot.Value);
                    break;
            }
        };

        UserRadioGroup splitPanelScaling = new("splitPanelScalingSetting", 0, [splitPanelFixedSensorScalingMenuItem, splitPanelFixedPlotScalingMenuItem, splitPanelPercentageScalingMenuItem], _settings);
        splitPanelScaling.Changed += delegate { ApplySplitPanelScaling(splitPanelScaling.Value); };
        ApplySplitPanelScaling(splitPanelScaling.Value);

        _plotForm.FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing)
                return;

            // just switch off the plotting when the user closes the form
            if (_plotLocation.Value == 0)
                _showPlot.Value = false;

            e.Cancel = true;
        };

        void MoveOrResizePlotForm(object sender, EventArgs e)
        {
            if (_plotForm.WindowState == FormWindowState.Minimized)
                return;

            _settings.SetValue("plotForm.Location.X", _plotForm.Bounds.X);
            _settings.SetValue("plotForm.Location.Y", _plotForm.Bounds.Y);
            _settings.SetValue("plotForm.Width", _plotForm.Bounds.Width);
            _settings.SetValue("plotForm.Height", _plotForm.Bounds.Height);
        }

        _plotForm.Move += MoveOrResizePlotForm;
        _plotForm.Resize += MoveOrResizePlotForm;

        _plotForm.VisibleChanged += delegate
        {
            Rectangle bounds = new(_plotForm.Location, _plotForm.Size);
            Rectangle intersection = Rectangle.Empty;
            foreach (Screen screen in Screen.AllScreens)
                intersection = Rectangle.Union(intersection, Rectangle.Intersect(screen.Bounds, bounds));

            if (intersection.Width < 20 || intersection.Height < 20 || !_settings.Contains("plotForm.Location.X"))
            {
                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                _plotForm.Location = new Point(area.Width / 2 - bounds.Width / 2, area.Height / 2 - bounds.Height / 2);
            }
        };

        VisibleChanged += delegate
        {
            if (Visible && _showPlot.Value && _plotLocation.Value == 0)
                _plotForm.Show();
            else
                _plotForm.Hide();
        };

        Theme.Current.Apply(_plotForm);
        _plotLayoutReady = true;
    }

    // Resizes the window together with the docked plot, so hiding the plot looks like cutting that part off.
    private void TogglePlotPanel(bool show)
    {
        if (show == !splitContainer.Panel2Collapsed)
            return;

        if (!_plotLayoutReady)
        {
            splitContainer.Panel2Collapsed = !show;
            return;
        }

        bool sideBySide = splitContainer.Orientation == Orientation.Vertical;
        bool resize = WindowState == FormWindowState.Normal && Visible;

        if (!show)
        {
            _plotPanelSize = (sideBySide ? splitContainer.Panel2.Width : splitContainer.Panel2.Height) + splitContainer.SplitterWidth;
            splitContainer.Panel2Collapsed = true;
            if (resize)
            {
                if (sideBySide)
                    Width -= _plotPanelSize;
                else
                    Height -= _plotPanelSize;

                MainForm_MoveOrResize(this, EventArgs.Empty);
            }

            return;
        }

        int size = _plotPanelSize > 0 ? _plotPanelSize : (sideBySide ? 400 : 250);
        int treeSize = sideBySide ? splitContainer.Panel1.Width : splitContainer.Panel1.Height;
        if (resize)
        {
            if (sideBySide)
                Width += size;
            else
                Height += size;

            MainForm_MoveOrResize(this, EventArgs.Empty);
        }

        splitContainer.Panel2Collapsed = false;
        splitContainer.SplitterDistance = Math.Max(splitContainer.Panel1MinSize, treeSize);
    }

    private void ApplySplitPanelScaling(int mode)
    {
        splitContainer.FixedPanel = mode switch
        {
            0 => FixedPanel.Panel1,
            1 => FixedPanel.Panel2,
            _ => FixedPanel.None,
        };
    }

    private void PlotSelectionChanged(object sender, EventArgs e)
    {
        List<ISensor> selected = [];
        Dictionary<ISensor, Color> colors = new();
        Color[] palette = PlotPanel.Palette;
        int colorIndex = 0;

        foreach (TreeNodeAdv node in treeView.AllNodes)
        {
            if (node.Tag is not SensorNode sensorNode)
                continue;

            if (sensorNode.Plot)
            {
                if (!sensorNode.PenColor.HasValue)
                    colors.Add(sensorNode.Sensor, palette[colorIndex % palette.Length]);

                selected.Add(sensorNode.Sensor);
            }

            colorIndex++;
        }

        // Resolve duplicates only after the stable default colors are assigned,
        // so colors jump around as little as possible when sensors are added or removed.
        HashSet<Color> usedColors = [];
        foreach (ISensor sensor in selected)
        {
            if (!colors.TryGetValue(sensor, out Color color))
                continue;

            if (usedColors.Contains(color))
            {
                foreach (Color candidate in palette)
                {
                    if (!colors.Values.Contains(candidate))
                    {
                        colors[sensor] = candidate;
                        usedColors.Add(candidate);
                        break;
                    }
                }
            }
            else
            {
                usedColors.Add(color);
            }
        }

        foreach (TreeNodeAdv node in treeView.AllNodes)
        {
            if (node.Tag is SensorNode { Plot: true, PenColor: not null } sensorNode)
                colors[sensorNode.Sensor] = sensorNode.PenColor.Value;
        }

        _sensorPlotColors = colors;
        _plotPanel.SetSensors(selected, colors, _plotStrokeThickness);
    }

    private void NodeCheckBox_IsVisibleValueNeeded(object sender, NodeControlValueEventArgs e)
    {
        e.Value = e.Node.Tag is SensorNode sensorNode && sensorNode.Sensor.SensorType != SensorType.Text && plotMenuItem.Checked;
    }

    private void ResetPlotMenuItem_Click(object sender, EventArgs e)
    {
        _computer.Accept(new SensorVisitor(delegate(ISensor s) { s.ClearValues(); }));
        _plotPanel.ClearHistory();
    }

    private void SubHardwareAdded(IHardware hardware, Node node)
    {
        if (node.Nodes.Any(x => x is HardwareNode hNode && hNode.Hardware.Identifier.ToString() == hardware.Identifier.ToString()))
            return;
        // Sensors are often activated after the startup visit, so they must pick up the selected window themselves.
        foreach (ISensor sensor in hardware.Sensors)
            sensor.ValuesTimeWindow = _sensorTimeWindow;
        hardware.SensorAdded += sensor => sensor.ValuesTimeWindow = _sensorTimeWindow;

        HardwareNode hardwareNode = new(hardware, _settings);
        hardwareNode.PlotSelectionChanged += PlotSelectionChanged;
        InsertSorted(node.Nodes, hardwareNode);
        foreach (IHardware subHardware in hardware.SubHardware)
            SubHardwareAdded(subHardware, hardwareNode);
    }

    private void HardwareAdded(IHardware hardware)
    {
        SubHardwareAdded(hardware, _root);
        PlotSelectionChanged(this, EventArgs.Empty);
    }

    private void HardwareRemoved(IHardware hardware)
    {
        var nodesToRemove = _root.Nodes
            .Where(node => node is HardwareNode hardwareNode && hardwareNode.Hardware == hardware)
            .ToArray();
        foreach (var hardwareNode in nodesToRemove)
        {
            _root.Nodes.Remove(hardwareNode);
            ((HardwareNode)hardwareNode).PlotSelectionChanged -= PlotSelectionChanged;
        }

        PlotSelectionChanged(this, EventArgs.Empty);
    }

    private void NodeTextBoxText_DrawText(object sender, DrawEventArgs e)
    {
        if (e.Node.Tag is Node node)
        {
            if (node.IsVisible)
            {
                if (plotMenuItem.Checked && node is SensorNode sensorNode && _sensorPlotColors.TryGetValue(sensorNode.Sensor, out Color color))
                    e.TextColor = color;
            }
            else
                e.TextColor = Color.DarkGray;
        }
    }

    private void NodeTextBoxText_EditorShowing(object sender, CancelEventArgs e)
    {
        e.Cancel = !(treeView.CurrentNode != null && (treeView.CurrentNode.Tag is SensorNode || treeView.CurrentNode.Tag is HardwareNode));
    }

    private void Timer_Tick(object sender, EventArgs e)
    {
        treeView.Invalidate();
        _systemTray.Redraw();
        _gadget?.Redraw();
        _wmiProvider?.Update();
        _plotPanel.InvalidatePlot();

        if (!backgroundUpdater.IsBusy)
            backgroundUpdater.RunWorkerAsync();

        RestoreCollapsedNodeState(treeView.Root);
        if (_fitColumns.Value && _sensorColumnContentChanged)
            FitSensorColumn();

        if (_nextUpdateCheckTime != DateTime.MinValue && _nextUpdateCheckTime < DateTime.Now)
        {
            _ = Updater.CheckForUpdatesAsync(Updater.CheckUpdatesMode.AutoUpdate);
            _nextUpdateCheckTime = _autoUpdate.Value ? DateTime.Now.AddHours(24) : DateTime.MinValue;
        }
    }

    private void SaveConfiguration()
    {
        if (_settings == null)
            return;

        foreach (TreeColumn column in treeView.Columns.Skip(1))
            _settings.SetValue("treeView.Columns." + column.Header + ".Width", column.Width);

        _plotPanel.SetCurrentSettings();

        _settings.SetValue("listenerIp", Server.ListenerIp);
        _settings.SetValue("listenerPort", Server.ListenerPort);
        _settings.SetValue("authenticationEnabled", Server.AuthEnabled);
        _settings.SetValue("authenticationUserName", Server.UserName);
        _settings.SetValue("authenticationPassword", Server.PasswordSHA256);

        _settings.Save();
    }

    private void MainForm_Load(object sender, EventArgs e)
    {
        Rectangle newBounds = new()
        {
            X = _settings.GetValue("mainForm.Location.X", Location.X),
            Y = _settings.GetValue("mainForm.Location.Y", Location.Y),
            Width = _settings.GetValue("mainForm.Width", 700),
            Height = _settings.GetValue("mainForm.Height", 640)
        };

        Rectangle fullWorkingArea = new(int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);

        foreach (Screen screen in Screen.AllScreens)
            fullWorkingArea = Rectangle.Union(fullWorkingArea, screen.Bounds);

        Rectangle intersection = Rectangle.Intersect(fullWorkingArea, newBounds);
        if (intersection.Width < 20 || intersection.Height < 20 || !_settings.Contains("mainForm.Location.X"))
        {
            newBounds.X = (Screen.PrimaryScreen.WorkingArea.Width / 2) - (newBounds.Width / 2);
            newBounds.Y = (Screen.PrimaryScreen.WorkingArea.Height / 2) - (newBounds.Height / 2);
        }

        Bounds = newBounds;

        RestoreCollapsedNodeState(treeView.Root);
        FitSensorColumn();
    }

    // The tree view expands every node it rebuilds, so collapse the ones that were collapsed.
    private void TreeModel_NodesRebuilt(object sender, TreePathEventArgs e)
    {
        _sensorColumnContentChanged = true;
        TreeNodeAdv node = treeView.FindNode(e.Path);
        if (node != null)
            RestoreCollapsedNodeState(node);
    }

    private static void RestoreCollapsedNodeState(TreeNodeAdv node)
    {
        foreach (TreeNodeAdv child in node.Children)
            RestoreCollapsedNodeState(child);

        if (node.IsExpanded && node.Tag is IExpandPersistNode { Expanded: false })
            node.Collapse(false);
    }

    private void CloseApplication(object sender, EventArgs e)
    {
        FormClosed -= CloseApplication;
        if (InvokeRequired)
        {
            Invoke(new EventHandler(CloseApplication), sender, e);
            return;
        }

        Visible = false;

        backgroundUpdater?.Dispose();
        timer.Enabled = false;
        timer?.Dispose();

        _systemTray.IsMainIconEnabled = false;
        _systemTray?.Dispose();

        if (_runWebServer.Value)
            Server?.Quit();

        _computer?.Close();

        SaveConfiguration();

        Close();
        Application.Exit();
    }

    private void menuItemSite_Click(object sender, EventArgs e)
    {
        Updater.VisitAppSite();
    }

    private void menuItemCheckUpdates_Click(object sender, EventArgs e)
    {
        Updater.CheckForUpdates(Updater.CheckUpdatesMode.AllMessages);
    }

    private void AboutMenuItem_Click(object sender, EventArgs e)
    {
        _ = new AboutBox().ShowDialog();
    }

    private void TreeView_CollapsedOrExpanded(object sender, TreeViewAdvEventArgs info)
    {
        if (info.RaisedByUser && info.Node.Tag is IExpandPersistNode expandPersistNode)
            expandPersistNode.Expanded = info.Node.IsExpanded;
    }

    private void TreeView_KeyDown(object sender, KeyEventArgs e)
    {
        var node = treeView.SelectedNode;
        if (node is {Tag: HardwareNode hardwareNode} && e.KeyCode == Keys.H && e.Control)
        {
            treeView.SelectedNode = node.NextNode ?? node.PreviousNode;
            hardwareNode.SetSensorsVisible(!hardwareNode.IsVisible);
            e.SuppressKeyPress = true;
            e.Handled = true;
            return;
        }

        if (node is not {Tag: SensorNode sensorNode} || sensorNode.Sensor == null)
            return;
        if (e.KeyCode == Keys.H && e.Control)
        {
            treeView.SelectedNode = node.NextNode ?? node.PreviousNode;
            sensorNode.IsVisible = !sensorNode.IsVisible;
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.P && e.Control)
        {
            ShowParameterForm(sensorNode.Sensor);
        }
        else if (e.KeyCode == Keys.R && e.Control)
        {
            sensorNode.PenColor = null;
            // treeView.SelectedNode = node.NextNode ?? node.PreviousNode;
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.T && e.Control)
        {
            if (!_systemTray.Add(sensorNode.Sensor))
                _systemTray.Remove(sensorNode.Sensor);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.G && e.Control && e.Shift)
        {
            _gadget.SetGraph(sensorNode.Sensor, !_gadget.GetGraph(sensorNode.Sensor));
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.G && e.Control)
        {
            if (!_gadget.Add(sensorNode.Sensor))
                _gadget.Remove(sensorNode.Sensor);
            e.Handled = true;
        }
    }

    private void TreeView_Click(object sender, EventArgs e)
    {
        if (e is not MouseEventArgs m || (m.Button != MouseButtons.Left && m.Button != MouseButtons.Right))
            return;

        NodeControlInfo info = treeView.GetNodeControlInfoAt(new Point(m.X, m.Y));
        if (info.Node == null)
            return;

        treeView.SelectedNode = info.Node;
        if (m.Button != MouseButtons.Right)
            return;

        ToolStripMenuItem item;
        switch (info.Node.Tag) {
            case SensorNode node when node.Sensor != null: {
                treeContextMenu.Items.Clear();
                if (node.Sensor.Parameters.Count > 0)
                {
                    item = new ToolStripMenuItem("Parameters... (Ctrl+P)");
                    item.Click += delegate { ShowParameterForm(node.Sensor); };
                    treeContextMenu.Items.Add(item);
                }

                if (nodeTextBoxText.EditEnabled)
                {
                    item = new ToolStripMenuItem("Rename (F2)");
                    item.Click += delegate { nodeTextBoxText.BeginEdit(); };
                    treeContextMenu.Items.Add(item);

                    if (node.HasCustomName)
                        AddRevertNameMenuItem(node);
                }

                if (node.IsVisible)
                {
                    item = new ToolStripMenuItem("Hide (Ctrl+H)");
                    item.Click += delegate { node.IsVisible = false; };
                    treeContextMenu.Items.Add(item);
                }
                else
                {
                    item = new ToolStripMenuItem("Unhide (Ctrl+H)");
                    item.Click += delegate { node.IsVisible = true; };
                    treeContextMenu.Items.Add(item);
                }

                treeContextMenu.Items.Add(new ToolStripSeparator());
                item = new ToolStripMenuItem("Pen Color...");
                item.Click += delegate
                {
                    using (var dialog = new ColorDialog())
                    {
                        dialog.Color = node.PenColor.GetValueOrDefault();
                        if (dialog.ShowDialog() == DialogResult.OK)
                            node.PenColor = dialog.Color;
                    }
                };
                treeContextMenu.Items.Add(item);

                if (node.PenColor != null)
                {
                    item = new ToolStripMenuItem("Reset Pen Color (Ctrl+R)");
                    item.Click += delegate { node.PenColor = null; };
                    treeContextMenu.Items.Add(item);
                }

                treeContextMenu.Items.Add(new ToolStripSeparator());
                item = new ToolStripMenuItem("Show in Tray (Ctrl+T)") { Checked = _systemTray.Contains(node.Sensor) };
                item.Click += (s, _) =>
                {
                    if (s is not ToolStripMenuItem menuItem)
                        return;
                    if (menuItem.Checked)
                        _systemTray.Remove(node.Sensor);
                    else
                        _systemTray.Add(node.Sensor);
                };
                treeContextMenu.Items.Add(item);

                if (_gadget != null)
                {
                    item = new ToolStripMenuItem("Show in Gadget (Ctrl+G)") { Checked = _gadget.Contains(node.Sensor) };
                    item.Click += (s, _) =>
                    {
                        if (s is not ToolStripMenuItem menuItem)
                            return;
                        if (menuItem.Checked)
                            _gadget.Remove(node.Sensor);
                        else
                            _gadget.Add(node.Sensor);
                    };
                    treeContextMenu.Items.Add(item);

                    // Text values cannot be represented as a gauge.
                    var supportGraphic = node.Sensor.SensorType != SensorType.Text;
                    if (supportGraphic)
                    {
                        bool graph = _gadget.GetGraph(node.Sensor);
                        item = new ToolStripMenuItem("Graph in Gadget (Ctrl+Shift+G)") { Checked = graph };
                        item.Click += (s, _) =>
                        {
                            if (s is ToolStripMenuItem menuItem)
                                _gadget.SetGraph(node.Sensor, !menuItem.Checked);
                        };
                        treeContextMenu.Items.Add(item);

                        item = new ToolStripMenuItem("Gadget Color...");
                        item.Click += delegate
                        {
                            using var dialog = new ColorDialog();
                            dialog.Color = _gadget.GetColor(node.Sensor).GetValueOrDefault();
                            if (dialog.ShowDialog() == DialogResult.OK)
                                _gadget.SetColor(node.Sensor, dialog.Color);
                        };
                        treeContextMenu.Items.Add(item);

                        if (_gadget.GetColor(node.Sensor) != null)
                        {
                            item = new ToolStripMenuItem("Reset Gadget Color");
                            item.Click += delegate { _gadget.SetColor(node.Sensor, null); };
                            treeContextMenu.Items.Add(item);
                        }
                    }
                }

                if (node.Sensor.Control != null)
                {
                    treeContextMenu.Items.Add(new ToolStripSeparator());
                    IControl control = node.Sensor.Control;
                    ToolStripMenuItem controlItem = new("Control");
                    ToolStripItem defaultItem = new ToolStripMenuItem("Default") { Checked = control.ControlMode == ControlMode.Default };
                    controlItem.DropDownItems.Add(defaultItem);
                    defaultItem.Click += delegate { control.SetDefault(); };
                    ToolStripMenuItem manualItem = new("Manual");
                    controlItem.DropDownItems.Add(manualItem);
                    manualItem.Checked = control.ControlMode == ControlMode.Software;
                    for (int i = 0; i <= 100; i += 5)
                    {
                        if (!(i <= control.MaxSoftwareValue) || !(i >= control.MinSoftwareValue))
                            continue;
                        item = new ToolStripRadioButtonMenuItem(i + " %");
                        manualItem.DropDownItems.Add(item);
                        item.Checked = control.ControlMode == ControlMode.Software && Math.Round(control.SoftwareValue) == i;
                        int softwareValue = i;
                        item.Click += delegate { control.SetSoftware(softwareValue); };
                    }
                    treeContextMenu.Items.Add(controlItem);
                }
                treeContextMenu.Show(treeView, new Point(m.X, m.Y));
                break;
            }
            case HardwareNode hardwareNode when hardwareNode.Hardware != null: {
                treeContextMenu.Items.Clear();
                if (nodeTextBoxText.EditEnabled)
                {
                    item = new ToolStripMenuItem("Rename (F2)");
                    item.Click += delegate { nodeTextBoxText.BeginEdit(); };
                    treeContextMenu.Items.Add(item);

                    if (hardwareNode.HasCustomName)
                        AddRevertNameMenuItem(hardwareNode);
                }

                bool hardwareVisible = hardwareNode.IsVisible;
                item = new ToolStripMenuItem(hardwareVisible ? "Hide (Ctrl+H)" : "Unhide (Ctrl+H)");
                item.Click += delegate { hardwareNode.SetSensorsVisible(!hardwareVisible); };
                treeContextMenu.Items.Add(item);

                treeContextMenu.Show(treeView, new Point(m.X, m.Y));
                break;
            }
        }
    }

    private void AddRevertNameMenuItem(Node node)
    {
        var item = new ToolStripMenuItem("Revert to Default");
        item.Click += delegate
        {
            node.Text = string.Empty;
            _sensorColumnContentChanged = true;
            treeView.Invalidate();
        };
        treeContextMenu.Items.Add(item);
    }

    private void SaveReportMenuItem_Click(object sender, EventArgs e)
    {
        string report = _computer.GetReport();
        if (saveFileDialog.ShowDialog() == DialogResult.OK)
        {
            using (TextWriter w = new StreamWriter(saveFileDialog.FileName))
            {
                w.Write(report);
            }
        }
    }

    private void SysTrayHideShow()
    {
        Visible = !Visible;
        if (Visible)
            Activate();
    }

    protected override void WndProc(ref Message m)
    {
        if (_minimizeToTray.Value && m.Msg == WinApiHelper.WM_SYS_COMMAND && m.WParam.ToInt64() == WinApiHelper.SC_MINIMIZE)
        {
            SysTrayHideShow();
        }
        //else if (m.Msg == WinApiHelper.WM_WININICHANGE && Marshal.PtrToStringUni(m.LParam) == "ImmersiveColorSet" && Theme.IsAutoThemeEnabled)
        //{
        //    Theme.SetAutoTheme();
        //}
        else if (_minimizeOnClose.Value && m.Msg == WinApiHelper.WM_SYS_COMMAND && m.WParam.ToInt64() == WinApiHelper.SC_CLOSE)
        {
            //Apparently the user wants to minimize rather than close
            //Now we still need to check if we're going to the tray or not
            //Note: the correct way to do this would be to send out SC_MINIMIZE,
            //but since the code here is so simple,
            //that would just be a waste of time.
            if (_minimizeToTray.Value)
                SysTrayHideShow();
            else
                WindowState = FormWindowState.Minimized;
        }
        else if (m.Msg == WinApiHelper.WM_SHOWME)
        {
            Visible = true;
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            WinApiHelper.SetForegroundWindow(Handle);
        }
        else
        {
            base.WndProc(ref m);
        }
    }

    private void HideShowClick(object sender, EventArgs e)
    {
        SysTrayHideShow();
    }

    private void ShowParameterForm(ISensor sensorForm)
    {
        ParameterForm form = new() { Parameters = sensorForm.Parameters, captionLabel = { Text = sensorForm.Name } };
        form.ShowDialog();
    }

    private void TreeView_NodeMouseDoubleClick(object sender, TreeNodeAdvMouseEventArgs e)
    {
        if (e.Node.Tag is SensorNode node && node.Sensor != null && node.Sensor.Parameters.Count > 0)
            ShowParameterForm(node.Sensor);
    }

    private void CelsiusMenuItem_Click(object sender, EventArgs e)
    {
        celsiusMenuItem.Checked = true;
        UnitManager.IsFahrenheitUsed = fahrenheitMenuItem.Checked = false;
        _settings.SetValue("TemperatureInFahrenheit", UnitManager.IsFahrenheitUsed);
    }

    private void FahrenheitMenuItem_Click(object sender, EventArgs e)
    {
        celsiusMenuItem.Checked = false;
        UnitManager.IsFahrenheitUsed = fahrenheitMenuItem.Checked = true;
        _settings.SetValue("TemperatureInFahrenheit", UnitManager.IsFahrenheitUsed);
    }

    private void ResetMinMaxMenuItem_Click(object sender, EventArgs e)
    {
        _computer.Accept(new SensorVisitor(delegate(ISensor sensorClick)
        {
            sensorClick.ResetMin();
            sensorClick.ResetMax();
        }));
    }

    private void MainForm_MoveOrResize(object sender, EventArgs e)
    {
        if (WindowState != FormWindowState.Minimized)
        {
            _settings.SetValue("mainForm.Location.X", Bounds.X);
            _settings.SetValue("mainForm.Location.Y", Bounds.Y);
            _settings.SetValue("mainForm.Width", Bounds.Width);
            _settings.SetValue("mainForm.Height", Bounds.Height);
        }
    }

    private void ResetClick(object sender, EventArgs e)
    {
        if (_resetting || _lastPowerResetTime.AddMilliseconds(1500) > DateTime.Now)
            return;

        _resetting = true;
        _lastPowerResetTime = DateTime.Now;

        // disable the fallback MainIcon during reset, otherwise icon visibility
        // might be lost
        _systemTray.IsMainIconEnabled = false;
        _computer.Reset();
        // restore the MainIcon setting
        _systemTray.IsMainIconEnabled = _minimizeToTray.Value;
        _resetting = false;
    }

    private void TreeView_MouseMove(object sender, MouseEventArgs e)
    {
        _selectionDragging &= (e.Button & (MouseButtons.Left | MouseButtons.Right)) > 0;
        if (_selectionDragging)
            treeView.SelectedNode = treeView.GetNodeAt(e.Location) ?? treeView.SelectedNode;
    }

    private void TreeView_MouseDown(object sender, MouseEventArgs e)
    {
        _selectionDragging = true;
    }

    private void TreeView_MouseUp(object sender, MouseEventArgs e)
    {
        _selectionDragging = false;
    }

    private void TreeView_SizeChanged(object sender, EventArgs e)
    {
        UpdateSensorColumnWidth();
    }

    // Keeps the columns as wide as the window: the next visible column takes or gives the difference.
    private void FillWithNextColumn(TreeColumn column)
    {
        if (_fitColumns.Value)
            return;

        TreeColumn nextColumn = treeView.Columns.Skip(treeView.Columns.IndexOf(column) + 1).FirstOrDefault(c => c.IsVisible);
        if (nextColumn == null)
            return;

        int diff = treeView.Width - treeView.Columns.Where(c => c.IsVisible).Sum(c => c.Width);
        nextColumn.Width = Math.Max(20, nextColumn.Width + diff);
    }

    private void TreeView_ColumnWidthChanged(object sender, TreeColumnEventArgs e)
    {
        if (!_fitColumns.Value)
            return;

        // A width other than the one set by UpdateSensorColumnWidth comes from the user: dragging the divider keeps it,
        // a double click on the divider sets the content width and returns to the automatic one.
        if (e.Column == sensor && sensor.Width != _sensorColumnWidth)
        {
            _customSensorColumnWidth = sensor.Width == _sensorColumnContentWidth ? 0 : Math.Max(20, sensor.Width);
            if (_customSensorColumnWidth > 0)
                _settings.SetValue(CustomSensorColumnWidthSetting, _customSensorColumnWidth);
            else
                _settings.Remove(CustomSensorColumnWidthSetting);
        }

        UpdateSensorColumnWidth();
    }

    private void FitSensorColumn()
    {
        if (_fitColumns.Value)
        {
            _sensorColumnContentChanged = false;
            _sensorColumnContentWidth = treeView.GetColumnContentWidth(sensor);
        }

        UpdateSensorColumnWidth();
    }

    private void UpdateSensorColumnWidth()
    {
        int available = treeView.Width - treeView.Columns.Skip(1).Where(c => c.IsVisible).Sum(c => c.Width);

        // The size changes for the first time in InitializeComponent, before the option is created.
        if (_fitColumns is not { Value: true })
        {
            sensor.Width = available;
            return;
        }

        int width = _customSensorColumnWidth > 0 ? _customSensorColumnWidth : _sensorColumnContentWidth;
        if (width == 0)
            return;

        // The free space is left after the last column. The sensor column shrinks when the window is too narrow for all columns.
        _sensorColumnWidth = Math.Max(20, Math.Min(width, available));
        sensor.Width = _sensorColumnWidth;
    }

    private void ServerInterfacePortMenuItem_Click(object sender, EventArgs e)
    {
        new InterfacePortForm(this).ShowDialog();
    }

    private void AuthWebServerMenuItem_Click(object sender, EventArgs e)
    {
        new AuthForm(this).ShowDialog();
    }

    private void perSessionFileRotationMenuItem_Click(object sender, EventArgs e)
    {
        dailyFileRotationMenuItem.Checked = false;
        perSessionFileRotationMenuItem.Checked = true;
        _logger.FileRotationMethod = LoggerFileRotation.PerSession;
        _settings.SetValue("logger.fileRotation", (int)LoggerFileRotation.PerSession);
    }

    private void dailyFileRotationMenuItem_Click(object sender, EventArgs e)
    {
        dailyFileRotationMenuItem.Checked = true;
        perSessionFileRotationMenuItem.Checked = false;
        _logger.FileRotationMethod = LoggerFileRotation.Daily;
        _settings.SetValue("logger.fileRotation", (int)LoggerFileRotation.Daily);
    }

    private void LogFolderMenuItem_Click(object sender, EventArgs e)
    {
        using FolderBrowserDialog dialog = new()
        {
            Description = "Select folder for log files",
            SelectedPath = _logger.LogFilePath,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _logger.LogFilePath = dialog.SelectedPath;
            _settings.SetValue("logger.filePath", dialog.SelectedPath);
        }
    }

    private void PortableModeMenu_Click(object sender, EventArgs e)
    {
        //var dlg = new SaveFileDialog
        //{
        //    DefaultExt = ".config",
        //    FileName = "OpenHardwareMonitor.config",
        //    Filter = "Config files|*.config",
        //    RestoreDirectory = false,
        //    Title = "Export Settings As",
        //    InitialDirectory = Path.GetDirectoryName(Application.ExecutablePath),
        //};
        //if (dlg.ShowDialog() != DialogResult.OK)
        //    return;
        //var oldPortableValue = _settings.IsPortable;
        _settings.IsPortable = !_settings.IsPortable;
        portableModeMenuItem.Checked = _settings.IsPortable;
        _settings.Save();
        Updater.RestartApp();
        //if (!oldPortableValue)
        //    _settings.IsPortable = oldPortableValue;
        //MessageBox.Show("Settings export completed successfully!", "Export Settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
