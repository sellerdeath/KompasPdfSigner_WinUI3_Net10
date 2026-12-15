using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KompasPdfSigner.Models;
using KompasPdfSigner.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace KompasPdfSigner
{
    public sealed partial class MainWindow : Window
    {
        private sealed class SignerRowControls
        {
            public StampRowConfig Model { get; set; }
            public CheckBox ChkEnabled { get; set; }
            public TextBox TxtFio { get; set; }
            public TextBox TxtDate { get; set; }
            public Button BtnPickPng { get; set; }
            public Button BtnClearPng { get; set; }
            public Image ImgPreview { get; set; }
            public Border PreviewBorder { get; set; }
        }

        public ObservableCollection<LogEntry> LogEntries { get; } = new ObservableCollection<LogEntry>();

        private readonly IntPtr _hwnd;
        private readonly ThemeHelper _themeHelper = new ThemeHelper();
        private readonly AppNotificationService _notifications = new AppNotificationService();
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private readonly DispatcherQueueTimer _uiSyncTimer;
        private readonly SemaphoreSlim _dialogLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentQueue<LogEntry> _pendingLogs = new ConcurrentQueue<LogEntry>();
        private readonly List<SignerRowControls> _rowControls = new List<SignerRowControls>();

        private volatile bool _enableNotifications = true;
        private volatile int _processedFilesCount;
        private volatile int _totalFilesCount;
        private volatile int _totalSignaturesCount;
        private volatile string _currentFileDisplay = "Ожидание запуска...";
        private volatile bool _isProcessing;

        private AppSettings _settings = new AppSettings();
        private CancellationTokenSource _processCts;
        private CancellationTokenSource _scanCts;
        private List<string> _filesToProcess = new List<string>();
        private Func<Task> _pendingDeferredDialog;
        private AppThemePreference _currentThemePref = AppThemePreference.System;
        private Win10TopBorderFix _win10TopBorderFix;
        private bool _isInitialized;
        private bool _isUpdatingProfileCombo;
        private bool _isClosed;

        public MainWindow()
        {
            InitializeComponent();

            _hwnd = WindowNative.GetWindowHandle(this);

            ConfigureWindowChromeAndBackdrop();

            _uiSyncTimer = DispatcherQueue.CreateTimer();
            _uiSyncTimer.Interval = TimeSpan.FromMilliseconds(150);
            _uiSyncTimer.IsRepeating = true;
            _uiSyncTimer.Tick += UiSyncTimer_Tick;

            _themeHelper.SystemThemeChanged += () =>
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!_isClosed && _currentThemePref == AppThemePreference.System)
                        ApplyCurrentTheme();
                });
            };

            Activated += MainWindow_Activated;
            AppWindow.Changed += AppWindow_Changed;
            AppWindow.Closing += AppWindow_Closing;

            _notifications.ActionInvoked += OnNotificationActionInvoked;
            _notifications.Initialize();

            LoadSavedUserSettings();
            _isInitialized = true;

            ApplyCurrentTheme();
            ScheduleFileListScan(debounceMs: 0);
        }

        private void ConfigureWindowChromeAndBackdrop()
        {
            try
            {
                if (MicaController.IsSupported())
                    SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                else if (DesktopAcrylicController.IsSupported())
                    SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch { }

            try
            {
                string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.ico");
                if (File.Exists(icoPath))
                    AppWindow.SetIcon(icoPath);
            }
            catch { }

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                ExtendsContentIntoTitleBar = true;
                SetTitleBar(AppTitleBar);
            }

            _win10TopBorderFix = Win10TopBorderFix.AttachIfNeeded(_hwnd);
            UpdateWin10TopBorderVisibility();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = 1020;
                presenter.PreferredMinimumHeight = 690;
            }

            AppWindow.Resize(new SizeInt32(1140, 780));
            CenterOnPrimaryDisplay();
        }

        private void CenterOnPrimaryDisplay()
        {
            try
            {
                var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    var wa = displayArea.WorkArea;
                    int x = wa.X + (wa.Width - AppWindow.Size.Width) / 2;
                    int y = wa.Y + (wa.Height - AppWindow.Size.Height) / 2;
                    AppWindow.Move(new PointInt32(Math.Max(wa.X, x), Math.Max(wa.Y, y)));
                }
            }
            catch { }
        }

        private void OnNotificationActionInvoked(string action, string outPath)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (_isClosed)
                    return;

                if (string.Equals(action, "openFolder", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(outPath))
                {
                    OpenFolderInExplorer(outPath);
                    return;
                }

                if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                    p.Restore();

                Activate();
                TaskbarHelper.StopFlash(_hwnd);
                TryTriggerPendingDialog();
            });
        }

        private void ApplyCurrentTheme()
        {
            _themeHelper.ApplyTheme(RootGrid, AppWindow, _hwnd, _currentThemePref);
        }

        private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized)
                return;

            _currentThemePref = CmbTheme.SelectedIndex switch
            {
                1 => AppThemePreference.Light,
                2 => AppThemePreference.Dark,
                _ => AppThemePreference.System
            };

            ApplyCurrentTheme();
            SaveCurrentUserSettings();
        }

        private void ChkNotifications_Click(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
                return;

            _enableNotifications = ChkNotifications.IsChecked == true;
            SaveCurrentUserSettings();
        }

        private void ChkWhiteout_Click(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
                return;

            SaveCurrentUserSettings();
        }

        private void ChkTopLeftStamp_Click(object sender, RoutedEventArgs e)
        {
            UpdateTopLeftControlsState();
            if (_isInitialized)
                SaveCurrentUserSettings();
        }

        private void UpdateTopLeftControlsState(bool isBusy = false)
        {
            bool enabled = !isBusy && ChkTopLeftStamp.IsChecked == true;
            ChkTopLeftStamp.IsEnabled = !isBusy;
            TxtTopLeftImagePath.IsEnabled = enabled;
            BtnPickTopLeftImage.IsEnabled = enabled;
            BtnClearTopLeftImage.IsEnabled = enabled;
            NumTopLeftX.IsEnabled = enabled;
            NumTopLeftY.IsEnabled = enabled;
            NumTopLeftW.IsEnabled = enabled;
            NumTopLeftH.IsEnabled = enabled;
            TopLeftPreviewBorder.Opacity = enabled ? 1.0 : 0.45;
        }

        private async void UpdateTopLeftPreview(string imagePath)
        {
            TxtTopLeftImagePath.Text = imagePath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
            {
                try
                {
                    byte[] bytes = await File.ReadAllBytesAsync(imagePath);
                    using var inStream = new InMemoryRandomAccessStream();
                    await inStream.AsStreamForWrite().WriteAsync(bytes, 0, bytes.Length);
                    inStream.Seek(0);

                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(inStream);
                    SoftwareBitmap softBmp = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied);

                    using (softBmp)
                    {
                        var source = new SoftwareBitmapSource();
                        await source.SetBitmapAsync(softBmp);
                        ImgTopLeftPreview.Source = source;
                        return;
                    }
                }
                catch
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.UriSource = new Uri(imagePath);
                        ImgTopLeftPreview.Source = bmp;
                        return;
                    }
                    catch { }
                }
            }
            ImgTopLeftPreview.Source = null;
        }

        private async void BtnPickTopLeftImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                InitializeWithWindow.Initialize(picker, _hwnd);

                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    _settings.TopLeftStamp ??= new TopLeftStampConfig();
                    _settings.TopLeftStamp.ImagePath = file.Path;
                    UpdateTopLeftPreview(file.Path);
                    SaveCurrentUserSettings();
                }
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора изображения", ex.Message);
            }
        }

        private void BtnClearTopLeftImage_Click(object sender, RoutedEventArgs e)
        {
            _settings.TopLeftStamp ??= new TopLeftStampConfig();
            _settings.TopLeftStamp.ImagePath = string.Empty;
            UpdateTopLeftPreview(string.Empty);
            SaveCurrentUserSettings();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                TaskbarHelper.StopFlash(_hwnd);
                TryTriggerPendingDialog();
            }
        }

        private void UpdateWin10TopBorderVisibility()
        {
            if (Win10TopBorder == null)
                return;

            if (TaskbarHelper.IsWindows11OrGreater)
            {
                Win10TopBorder.Visibility = Visibility.Collapsed;
                return;
            }

            bool isMaximized = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
            Win10TopBorder.Visibility = isMaximized ? Visibility.Collapsed : Visibility.Visible;
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPresenterChange || args.DidSizeChange)
                UpdateWin10TopBorderVisibility();

            if (args.DidPresenterChange && !IsWindowMinimized())
                TryTriggerPendingDialog();
        }

        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            _isClosed = true;
            _scanCts?.Cancel();
            _processCts?.Cancel();
            StopProcessingTimer();
            TaskbarHelper.StopFlash(_hwnd);
            TaskbarHelper.ClearProgress(_hwnd);
            _win10TopBorderFix?.Dispose();
            _notifications.Dispose();
            SaveCurrentUserSettings();
        }

        private bool IsWindowMinimized()
        {
            if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                return true;
            return TaskbarHelper.IsMinimized(_hwnd);
        }

        private void TryTriggerPendingDialog()
        {
            if (_isClosed || _pendingDeferredDialog == null || IsWindowMinimized())
                return;

            var factory = _pendingDeferredDialog;
            _pendingDeferredDialog = null;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
            {
                if (_isClosed) return;
                TaskbarHelper.StopFlash(_hwnd);
                await factory();
            });
        }

        // =========================================================================
        // Построение таблицы 6 строк подписантов + Профили
        // =========================================================================

        private void BuildSignerRowsUi(List<StampRowConfig> rows)
        {
            SignerRowsPanel.Children.Clear();
            _rowControls.Clear();

            foreach (StampRowConfig row in rows)
            {
                var grid = new Grid { ColumnSpacing = 6 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });

                var chk = new CheckBox
                {
                    Content = row.RoleLabel,
                    IsThreeState = false,
                    IsChecked = row.IsEnabled,
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (!row.SupportsForm2)
                    ToolTipService.SetToolTip(chk, "Используется только в чертежах (Форма 1); в спецификациях (Форма 2) этой строки нет");

                var txtFio = new TextBox
                {
                    Text = row.Fio ?? string.Empty,
                    PlaceholderText = "Фамилия",
                    VerticalAlignment = VerticalAlignment.Center
                };

                var txtDate = new TextBox
                {
                    Text = row.DateText ?? string.Empty,
                    PlaceholderText = "дд.мм.гг",
                    VerticalAlignment = VerticalAlignment.Center
                };

                var pngPanel = new Grid { ColumnSpacing = 4 };
                pngPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pngPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var btnPick = new Button
                {
                    Content = FormatPngButtonLabel(row.SignaturePngPath),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 5, 6, 5),
                    FontSize = 12
                };
                if (!string.IsNullOrWhiteSpace(row.SignaturePngPath))
                    ToolTipService.SetToolTip(btnPick, row.SignaturePngPath);

                var btnClear = new Button
                {
                    Content = "×",
                    Width = 28,
                    Padding = new Thickness(0)
                };
                ToolTipService.SetToolTip(btnClear, "Очистить факсимиле");

                Grid.SetColumn(btnPick, 0);
                Grid.SetColumn(btnClear, 1);
                pngPanel.Children.Add(btnPick);
                pngPanel.Children.Add(btnClear);

                var imgPreview = new Image
                {
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                var previewBorder = new Border
                {
                    Height = 30,
                    Width = 56,
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(2),
                    Background = GetThemeBrush("SignPreviewBgBrush"),
                    BorderBrush = GetThemeBrush("DialogSurfaceBorderBrush"),
                    Child = imgPreview
                };

                Grid.SetColumn(chk, 0);
                Grid.SetColumn(txtFio, 1);
                Grid.SetColumn(txtDate, 2);
                Grid.SetColumn(pngPanel, 3);
                Grid.SetColumn(previewBorder, 4);

                grid.Children.Add(chk);
                grid.Children.Add(txtFio);
                grid.Children.Add(txtDate);
                grid.Children.Add(pngPanel);
                grid.Children.Add(previewBorder);

                var ctrl = new SignerRowControls
                {
                    Model = row,
                    ChkEnabled = chk,
                    TxtFio = txtFio,
                    TxtDate = txtDate,
                    BtnPickPng = btnPick,
                    BtnClearPng = btnClear,
                    ImgPreview = imgPreview,
                    PreviewBorder = previewBorder
                };

                UpdateRowEnabledVisual(ctrl);
                UpdateRowPreview(ctrl);

                chk.Click += (s, e) =>
                {
                    ctrl.Model.IsEnabled = chk.IsChecked == true;
                    UpdateRowEnabledVisual(ctrl);
                    if (_isInitialized)
                        SaveCurrentUserSettings();
                };
                txtFio.TextChanged += (s, e) => ctrl.Model.Fio = txtFio.Text?.Trim() ?? string.Empty;
                txtDate.TextChanged += (s, e) => ctrl.Model.DateText = txtDate.Text?.Trim() ?? string.Empty;

                btnPick.Click += async (s, e) => await PickSignaturePngAsync(ctrl);
                btnClear.Click += (s, e) =>
                {
                    ctrl.Model.SignaturePngPath = string.Empty;
                    UpdateRowPreview(ctrl);
                    SaveCurrentUserSettings();
                };

                _rowControls.Add(ctrl);
                SignerRowsPanel.Children.Add(grid);
            }
        }

        private static string FormatPngButtonLabel(string pngPath)
        {
            if (string.IsNullOrWhiteSpace(pngPath))
                return "Выбрать PNG...";
            string fn = Path.GetFileNameWithoutExtension(pngPath);
            return fn.Length > 11 ? fn.Substring(0, 10) + "…" : fn;
        }

        private static void UpdateRowEnabledVisual(SignerRowControls ctrl)
        {
            bool enabled = ctrl.Model.IsEnabled;
            ctrl.TxtFio.IsEnabled = enabled;
            ctrl.TxtDate.IsEnabled = enabled;
            ctrl.BtnPickPng.IsEnabled = enabled;
            ctrl.BtnClearPng.IsEnabled = enabled;
            ctrl.PreviewBorder.Opacity = enabled ? 1.0 : 0.4;
        }

        private static void UpdateRowPreview(SignerRowControls ctrl)
        {
            string path = ctrl.Model.SignaturePngPath;
            ctrl.BtnPickPng.Content = FormatPngButtonLabel(path);
            ToolTipService.SetToolTip(ctrl.BtnPickPng, string.IsNullOrWhiteSpace(path) ? "Выбрать PNG-файл факсимиле с прозрачным фоном" : path);

            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.UriSource = new Uri(path);
                    ctrl.ImgPreview.Source = bmp;
                    return;
                }
                catch { }
            }

            ctrl.ImgPreview.Source = null;
        }

        private async Task PickSignaturePngAsync(SignerRowControls ctrl)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add(".png");
                InitializeWithWindow.Initialize(picker, _hwnd);

                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    ctrl.Model.SignaturePngPath = file.Path;
                    // Если фамилия ещё не введена — удобно подставить имя файла PNG (например, "Пирогов.png" -> "Пирогов")
                    if (string.IsNullOrWhiteSpace(ctrl.TxtFio.Text))
                    {
                        string guessed = Path.GetFileNameWithoutExtension(file.Path);
                        ctrl.TxtFio.Text = guessed;
                        ctrl.Model.Fio = guessed;
                    }
                    UpdateRowPreview(ctrl);
                    SaveCurrentUserSettings();
                }
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора PNG", ex.Message);
            }
        }

        private void BtnTodayDate_Click(object sender, RoutedEventArgs e)
        {
            TxtBulkDate.Text = DateTime.Now.ToString("dd.MM.yy");
        }

        private void BtnApplyDateAll_Click(object sender, RoutedEventArgs e)
        {
            string d = TxtBulkDate.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(d))
                d = DateTime.Now.ToString("dd.MM.yy");

            foreach (var ctrl in _rowControls)
            {
                if (ctrl.Model.IsEnabled)
                {
                    ctrl.TxtDate.Text = d;
                    ctrl.Model.DateText = d;
                }
            }
            SaveCurrentUserSettings();
        }

        private void RefreshProfileCombo(string selectName = null)
        {
            _isUpdatingProfileCombo = true;
            try
            {
                CmbProfile.Items.Clear();
                CmbProfile.Items.Add("(Текущий набор)");
                foreach (var p in _settings.Profiles)
                    CmbProfile.Items.Add(p.Name);

                int targetIdx = 0;
                if (!string.IsNullOrWhiteSpace(selectName))
                {
                    for (int i = 1; i < CmbProfile.Items.Count; i++)
                    {
                        if (string.Equals(CmbProfile.Items[i]?.ToString(), selectName, StringComparison.OrdinalIgnoreCase))
                        {
                            targetIdx = i;
                            break;
                        }
                    }
                }
                CmbProfile.SelectedIndex = targetIdx;
            }
            finally
            {
                _isUpdatingProfileCombo = false;
            }
        }

        private void CmbProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingProfileCombo)
                return;

            string selected = CmbProfile.SelectedItem?.ToString();
            var prof = _settings.Profiles.FirstOrDefault(p => string.Equals(p.Name, selected, StringComparison.OrdinalIgnoreCase));
            if (prof != null && prof.Rows.Count > 0)
            {
                _settings.CurrentRows = prof.Rows.Select(r => r.Clone()).ToList();
                SettingsAndLogStore.EnsureRowsSchema(_settings);
                BuildSignerRowsUi(_settings.CurrentRows);
                SaveCurrentUserSettings();
            }
        }

        private async void BtnSaveProfile_Click(object sender, RoutedEventArgs e)
        {
            var tbName = new TextBox
            {
                PlaceholderText = "Например: Полуприцепы / КМУ / Мусоровозы",
                Text = CmbProfile.SelectedIndex > 0 ? CmbProfile.SelectedItem?.ToString() ?? string.Empty : string.Empty
            };

            var res = await ShowDialogSerializedAsync(() => new ContentDialog
            {
                Title = "Сохранить профиль подписантов",
                Content = tbName,
                PrimaryButtonText = "Сохранить",
                CloseButtonText = "Отмена",
                DefaultButton = ContentDialogButton.Primary
            });

            if (res == ContentDialogResult.Primary)
            {
                string name = tbName.Text?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    return;

                SyncUiToSettings();
                var existing = _settings.Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                var snapshot = _settings.CurrentRows.Select(r => r.Clone()).ToList();

                if (existing != null)
                    existing.Rows = snapshot;
                else
                    _settings.Profiles.Add(new SignerProfile { Name = name, Rows = snapshot });

                _settings.SelectedProfileName = name;
                RefreshProfileCombo(name);
                SaveCurrentUserSettings();
            }
        }

        private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            if (CmbProfile.SelectedIndex <= 0)
                return;

            string name = CmbProfile.SelectedItem?.ToString();
            _settings.Profiles.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            _settings.SelectedProfileName = string.Empty;
            RefreshProfileCombo();
            SaveCurrentUserSettings();
        }

        private async void BtnTestPdf_Click(object sender, RoutedEventArgs e)
        {
            SyncUiToSettings();
            PdfStampSettings pdfSettings = BuildPdfStampSettings();

            try
            {
                string testPath = Path.Combine(Path.GetTempPath(), $"KompasPdfSigner_Test_{DateTime.Now:HHmmss}.pdf");
                await Task.Run(() => PdfStampSignerService.CreateTestPreviewPdf(testPath, pdfSettings));

                Process.Start(new ProcessStartInfo(testPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка генерации тестового PDF", ex.Message);
            }
        }

        // =========================================================================
        // Настройки и сканирование файлов
        // =========================================================================

        private void LoadSavedUserSettings()
        {
            _settings = SettingsAndLogStore.LoadSettings();

            TxtBulkDate.Text = DateTime.Now.ToString("dd.MM.yy");
            CmbFileFilter.SelectedIndex = Math.Clamp(_settings.FileFilterIndex, 0, 4);
            CmbPdfFormRule.SelectedIndex = Math.Clamp(_settings.PdfFormRuleIndex, 0, 2);
            CmbPdfColorMode.SelectedIndex = Math.Clamp(_settings.PdfColorModeIndex, 0, 2);
            CmbPdfDpi.SelectedIndex = _settings.PdfDpi switch
            {
                <= 150 => 0,
                <= 300 => 1,
                <= 600 => 2,
                _ => 3
            };
            CmbFont.SelectedIndex = Math.Clamp(_settings.FontChoiceIndex, 0, 2);
            ChkSubfolders.IsChecked = _settings.IncludeSubfolders;
            ChkWhiteout.IsChecked = _settings.WhiteoutBeforeWrite;
            NumOffsetX.Value = _settings.OffsetXMm;
            NumOffsetY.Value = _settings.OffsetYMm;

            int themeIdx = Math.Clamp(_settings.ThemeModeIndex, 0, 2);
            _currentThemePref = (AppThemePreference)themeIdx;
            CmbTheme.SelectedIndex = themeIdx;

            _enableNotifications = _settings.EnableNotifications;
            ChkNotifications.IsChecked = _settings.EnableNotifications;

            if (!string.IsNullOrWhiteSpace(_settings.LastSourceFolder))
                TxtSourceFolder.Text = _settings.LastSourceFolder;
            if (!string.IsNullOrWhiteSpace(_settings.LastOutputFolder))
                TxtOutputFolder.Text = _settings.LastOutputFolder;

            var tl = _settings.TopLeftStamp ?? new TopLeftStampConfig();
            ChkTopLeftStamp.IsChecked = tl.IsEnabled;
            NumTopLeftX.Value = tl.LeftMm;
            NumTopLeftY.Value = tl.TopMm;
            NumTopLeftW.Value = tl.WidthMm;
            NumTopLeftH.Value = tl.HeightMm;
            UpdateTopLeftPreview(tl.ImagePath);
            UpdateTopLeftControlsState();

            BuildSignerRowsUi(_settings.CurrentRows);
            RefreshProfileCombo(_settings.SelectedProfileName);
        }

        private void SyncUiToSettings()
        {
            _settings.LastSourceFolder = TxtSourceFolder.Text?.Trim() ?? string.Empty;
            _settings.LastOutputFolder = TxtOutputFolder.Text?.Trim() ?? string.Empty;
            _settings.FileFilterIndex = CmbFileFilter.SelectedIndex;
            _settings.IncludeSubfolders = ChkSubfolders.IsChecked == true;
            _settings.PdfFormRuleIndex = CmbPdfFormRule.SelectedIndex;
            _settings.PdfColorModeIndex = CmbPdfColorMode.SelectedIndex;
            _settings.PdfDpi = GetSelectedDpi();
            _settings.FontChoiceIndex = CmbFont.SelectedIndex;
            _settings.WhiteoutBeforeWrite = ChkWhiteout.IsChecked == true;
            _settings.OffsetXMm = double.IsFinite(NumOffsetX.Value) ? NumOffsetX.Value : 0.0;
            _settings.OffsetYMm = double.IsFinite(NumOffsetY.Value) ? NumOffsetY.Value : 0.0;
            _settings.ThemeModeIndex = (int)_currentThemePref;
            _settings.EnableNotifications = _enableNotifications;
            _settings.CurrentRows = _rowControls.Select(c => c.Model.Clone()).ToList();
            _settings.TopLeftStamp = BuildTopLeftStampConfig();
        }

        private TopLeftStampConfig BuildTopLeftStampConfig() => new TopLeftStampConfig
        {
            IsEnabled = ChkTopLeftStamp.IsChecked == true,
            ImagePath = TxtTopLeftImagePath.Text?.Trim() ?? string.Empty,
            LeftMm = double.IsFinite(NumTopLeftX.Value) ? NumTopLeftX.Value : 90.0,
            TopMm = double.IsFinite(NumTopLeftY.Value) ? NumTopLeftY.Value : 6.0,
            WidthMm = double.IsFinite(NumTopLeftW.Value) ? NumTopLeftW.Value : 70.0,
            HeightMm = double.IsFinite(NumTopLeftH.Value) ? NumTopLeftH.Value : 25.0
        };

        private void SaveCurrentUserSettings()
        {
            SyncUiToSettings();
            SettingsAndLogStore.SaveSettings(_settings);
        }

        private int GetSelectedDpi() => CmbPdfDpi.SelectedIndex switch
        {
            0 => 150,
            2 => 600,
            3 => 1200,
            _ => 300
        };

        private PdfExportOptions BuildPdfExportOptions() => new PdfExportOptions
        {
            ColorMode = (PdfColorMode)Math.Clamp(CmbPdfColorMode.SelectedIndex, 0, 2),
            Dpi = GetSelectedDpi()
        };

        private PdfStampSettings BuildPdfStampSettings() => new PdfStampSettings
        {
            Rows = _rowControls.Select(c => c.Model.Clone()).ToList(),
            FontChoice = (StampFontChoice)Math.Clamp(CmbFont.SelectedIndex, 0, 2),
            WhiteoutBeforeWrite = ChkWhiteout.IsChecked == true,
            OffsetXMm = double.IsFinite(NumOffsetX.Value) ? NumOffsetX.Value : 0.0,
            OffsetYMm = double.IsFinite(NumOffsetY.Value) ? NumOffsetY.Value : 0.0,
            TopLeftStamp = BuildTopLeftStampConfig()
        };

        private async void BtnBrowseSource_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, _hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    TxtSourceFolder.Text = folder.Path;
                    TxtOutputFolder.Text = Path.Combine(folder.Path, "Подписанные_PDF");
                }
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора папки", ex.Message);
            }
        }

        private async void BtnBrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, _hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                    TxtOutputFolder.Text = folder.Path;
            }
            catch (Exception ex)
            {
                await ShowSimpleMessageAsync("Ошибка выбора папки", ex.Message);
            }
        }

        private void TxtSourceFolder_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitialized) ScheduleFileListScan(250);
        }

        private void CmbFileFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitialized) ScheduleFileListScan(0);
        }

        private void ChkSubfolders_Click(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
                return;

            SaveCurrentUserSettings();
            ScheduleFileListScan(0);
        }

        private async void ScheduleFileListScan(int debounceMs)
        {
            _scanCts?.Cancel();
            var cts = new CancellationTokenSource();
            _scanCts = cts;
            var token = cts.Token;

            string folder = TxtSourceFolder.Text?.Trim() ?? string.Empty;
            string outFolder = TxtOutputFolder.Text?.Trim() ?? string.Empty;
            int filterIdx = CmbFileFilter.SelectedIndex;
            bool includeSub = ChkSubfolders.IsChecked == true;

            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, token);

                if (string.IsNullOrEmpty(folder))
                {
                    _filesToProcess = new List<string>();
                    LblFoundFilesCount.Text = "Найдено файлов: 0";
                    SetScanningIndicator(false);
                    return;
                }

                SetScanningIndicator(true);
                LblFoundFilesCount.Text = "Сканирование папки...";

                var (files, error) = await Task.Run(() => ScanFiles(folder, outFolder, filterIdx, includeSub, token), token);
                if (token.IsCancellationRequested)
                    return;

                if (!string.IsNullOrEmpty(error))
                {
                    _filesToProcess = new List<string>();
                    LblFoundFilesCount.Text = error;
                }
                else
                {
                    _filesToProcess = files;
                    int cdw = files.Count(f => f.EndsWith(".cdw", StringComparison.OrdinalIgnoreCase));
                    int spw = files.Count(f => f.EndsWith(".spw", StringComparison.OrdinalIgnoreCase));
                    int pdf = files.Count(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    LblFoundFilesCount.Text = $"Найдено файлов: {files.Count} (чертежей: {cdw}, СП: {spw}, PDF: {pdf})";
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!token.IsCancellationRequested)
                    SetScanningIndicator(false);
            }
        }

        private static (List<string> Files, string Error) ScanFiles(
            string folder,
            string excludeOutputFolder,
            int filterIdx,
            bool includeSubfolders,
            CancellationToken token)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return (new List<string>(), "Найдено файлов: 0 (папка не найдена)");

                string normalizedExclude = string.IsNullOrWhiteSpace(excludeOutputFolder)
                    ? string.Empty
                    : Path.GetFullPath(excludeOutputFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                var searchOpt = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                var list = new List<string>();

                foreach (string f in Directory.EnumerateFiles(folder, "*.*", searchOpt))
                {
                    token.ThrowIfCancellationRequested();

                    // Исключаем подпапку вывода, чтобы повторный прогон с «Включая подпапки» не подхватывал уже подписанные PDF
                    if (!string.IsNullOrEmpty(normalizedExclude) &&
                        includeSubfolders &&
                        Path.GetFullPath(f).StartsWith(normalizedExclude, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    bool match = filterIdx switch
                    {
                        1 => ext == ".cdw" || ext == ".spw",
                        2 => ext == ".cdw",
                        3 => ext == ".spw",
                        4 => ext == ".pdf",
                        _ => ext == ".cdw" || ext == ".spw" || ext == ".pdf"
                    };

                    if (match)
                        list.Add(f);
                }

                return (list, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return (new List<string>(), $"Ошибка доступа к папке: {ex.Message}");
            }
        }

        private void SetScanningIndicator(bool active)
        {
            RingScanning.IsActive = active;
            RingScanning.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        // =========================================================================
        // Пакетная обработка: Экспорт в PDF (STA КОМПАС-3D) -> Заполнение штампа (PDFsharp)
        // =========================================================================

        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                    tcs.SetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return tcs.Task;
        }

        private void EnqueueLog(string message, LogSeverity severity = LogSeverity.Info)
        {
            _pendingLogs.Enqueue(new LogEntry
            {
                FormattedLine = $"[{DateTime.Now:HH:mm:ss}] {message}",
                Severity = severity
            });
        }

        private void UiSyncTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            if (_isClosed) return;

            if (_isProcessing)
            {
                LblTimer.Text = $"Время: {_stopwatch.Elapsed.ToString(@"hh\:mm\:ss")}";
                LblCurrentFile.Text = $"Текущий файл: {_currentFileDisplay}";

                int done = _processedFilesCount;
                int total = _totalFilesCount;
                int signs = _totalSignaturesCount;

                PbProgress.Maximum = Math.Max(1, total);
                PbProgress.Value = done;
                LblProgressCounter.Text = $"Обработано файлов: {done} из {total} (проставлено подписей: {signs})";

                if (total > 0)
                {
                    bool cancelling = _processCts != null && _processCts.IsCancellationRequested;
                    TaskbarHelper.SetProgress(
                        _hwnd,
                        cancelling ? TaskbarProgressState.Paused : TaskbarProgressState.Normal,
                        (double)done / total);
                }
            }

            DrainPendingLogs(maxBatch: 100);
        }

        private void DrainPendingLogs(int maxBatch = int.MaxValue)
        {
            int drained = 0;
            LogEntry lastAdded = null;
            while (drained < maxBatch && _pendingLogs.TryDequeue(out var entry))
            {
                LogEntries.Add(entry);
                lastAdded = entry;
                drained++;
            }

            if (lastAdded != null && !IsWindowMinimized())
            {
                try { LstLog.ScrollIntoView(lastAdded); } catch { }
            }
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentUserSettings();

            PdfStampSettings pdfSettings = BuildPdfStampSettings();
            bool hasTopLeftData = pdfSettings.TopLeftStamp != null &&
                pdfSettings.TopLeftStamp.IsEnabled &&
                !string.IsNullOrWhiteSpace(pdfSettings.TopLeftStamp.ImagePath) &&
                File.Exists(pdfSettings.TopLeftStamp.ImagePath);

            bool hasAnyData = hasTopLeftData || pdfSettings.Rows.Any(r =>
                r.IsEnabled &&
                (!string.IsNullOrWhiteSpace(r.Fio) ||
                 !string.IsNullOrWhiteSpace(r.DateText) ||
                 (!string.IsNullOrWhiteSpace(r.SignaturePngPath) && File.Exists(r.SignaturePngPath))));

            if (!hasAnyData)
            {
                await ShowSimpleMessageAsync("Нет данных для заполнения", "Включите хотя бы одну строку штампа и укажите фамилию, дату или PNG-файл подписи.");
                return;
            }

            string sourceFolder = TxtSourceFolder.Text?.Trim() ?? string.Empty;
            string outFolder = TxtOutputFolder.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(outFolder) && !string.IsNullOrWhiteSpace(sourceFolder))
            {
                outFolder = Path.Combine(sourceFolder, "Подписанные_PDF");
                TxtOutputFolder.Text = outFolder;
            }

            int filterIdx = CmbFileFilter.SelectedIndex;
            bool includeSub = ChkSubfolders.IsChecked == true;
            int pdfFormRuleIdx = CmbPdfFormRule.SelectedIndex;

            SetUiBusyState(true);
            SetScanningIndicator(true);
            LblCurrentFile.Text = "Текущий файл: Поиск документов...";

            var (filesSnapshot, scanError) = await Task.Run(() => ScanFiles(sourceFolder, outFolder, filterIdx, includeSub, CancellationToken.None));
            SetScanningIndicator(false);

            if (!string.IsNullOrEmpty(scanError))
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", scanError);
                return;
            }

            _filesToProcess = filesSnapshot;
            if (filesSnapshot.Count == 0)
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", "В выбранной папке нет подходящих файлов (*.cdw, *.spw, *.pdf).");
                return;
            }

            if (string.IsNullOrWhiteSpace(outFolder))
            {
                SetUiBusyState(false);
                LblCurrentFile.Text = "Текущий файл: Ожидание запуска...";
                await ShowSimpleMessageAsync("Внимание", "Укажите папку сохранения подписанных PDF.");
                return;
            }

            Directory.CreateDirectory(outFolder);
            string logPath = Path.Combine(outFolder, $"signing_{DateTime.Now:yyyyMMdd_HHmm}.log");

            LogEntries.Clear();
            while (_pendingLogs.TryDequeue(out _)) { }

            var results = new List<SignFileResult>();
            _pendingDeferredDialog = null;
            _processedFilesCount = 0;
            _totalFilesCount = filesSnapshot.Count;
            _totalSignaturesCount = 0;
            _currentFileDisplay = "Инициализация...";
            _isProcessing = true;

            PbProgress.Maximum = filesSnapshot.Count;
            PbProgress.Value = 0;
            LblProgressCounter.Text = $"Обработано файлов: 0 из {filesSnapshot.Count}";
            LblTimer.Text = "Время: 00:00:00";

            TaskbarHelper.StopFlash(_hwnd);
            TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Normal, 0.0);

            _processCts = new CancellationTokenSource();
            var token = _processCts.Token;

            _stopwatch.Restart();
            _uiSyncTimer.Start();

            bool needsKompas = filesSnapshot.Any(f =>
                f.EndsWith(".cdw", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".spw", StringComparison.OrdinalIgnoreCase));

            PdfExportOptions exportOptions = BuildPdfExportOptions();

            EnqueueLog($"Запуск пакетной маркировки. Файлов: {filesSnapshot.Count} | Вывод: {outFolder}");
            if (!needsKompas)
            {
                EnqueueLog("В пачке только готовые PDF — КОМПАС-3D запускаться не будет.");
            }
            else
            {
                string colorLabel = exportOptions.ColorMode switch
                {
                    PdfColorMode.Color => "Цветной",
                    PdfColorMode.Grayscale => "Оттенки серого",
                    _ => "Чёрно-белый (ЕСКД)"
                };
                EnqueueLog($"Параметры экспорта Pdf2d.dll: {colorLabel}, {exportOptions.Dpi} DPI.");
            }

            try
            {
                var usedTargetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                await RunOnStaThreadAsync(() =>
                {
                    using var kompasExporter = needsKompas ? new KompasPdfExporterService() : null;

                    for (int i = 0; i < filesSnapshot.Count; i++)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        string file = filesSnapshot[i];
                        var started = DateTime.Now;
                        string fileName = Path.GetFileName(file);
                        string ext = Path.GetExtension(file).ToLowerInvariant();
                        _currentFileDisplay = fileName;

                        string targetPdfPath = PdfStampSignerService.BuildUniqueOutputPdfPath(sourceFolder, outFolder, file, usedTargetPaths);

                        var rec = new SignFileResult
                        {
                            SourcePath = file,
                            OutputPdfPath = targetPdfPath,
                            SourceFileName = fileName,
                            DocumentKind = ext == ".spw" ? "Спецификация" : (ext == ".cdw" ? "Чертёж" : "PDF")
                        };

                        try
                        {
                            StampFormType formType;
                            if (ext == ".pdf")
                            {
                                formType = PdfStampSignerService.ResolveFormForExistingPdf(file, pdfFormRuleIdx);
                                var (sizeInfo, filled, signs) = PdfStampSignerService.ApplyStampToPdf(file, targetPdfPath, formType, pdfSettings);
                                rec.AppliedForm = formType;
                                rec.SheetSizeInfo = sizeInfo;
                                rec.FilledRowsCount = filled;
                                rec.SignaturesPlaced = signs;
                            }
                            else
                            {
                                // 1. Экспортируем чертёж/спецификацию в PDF (исходник ReadOnly — не изменяется)
                                formType = kompasExporter.ExportToPdf(file, targetPdfPath, exportOptions);
                                // 2. Заполняем ФИО, даты и прозрачные PNG-факсимиле на 1-й странице PDF
                                var (sizeInfo, filled, signs) = PdfStampSignerService.ApplyStampToPdf(targetPdfPath, targetPdfPath, formType, pdfSettings);
                                rec.AppliedForm = formType;
                                rec.SheetSizeInfo = sizeInfo;
                                rec.FilledRowsCount = filled;
                                rec.SignaturesPlaced = signs;
                            }

                            rec.IsSuccess = true;
                            Interlocked.Add(ref _totalSignaturesCount, rec.SignaturesPlaced);

                            string formShort = rec.AppliedForm == StampFormType.Form2Specification ? "Форма 2" : "Форма 1";
                            string outPdfName = Path.GetFileName(targetPdfPath);
                            string renamedNote = string.Equals(outPdfName, Path.ChangeExtension(fileName, ".pdf"), StringComparison.OrdinalIgnoreCase)
                                ? string.Empty
                                : $" => {outPdfName}";
                            EnqueueLog($"[OK] {fileName}{renamedNote} ({rec.DocumentKind}, {formShort}, {rec.SheetSizeInfo}) -> строк: {rec.FilledRowsCount}, подписей: {rec.SignaturesPlaced}", LogSeverity.Success);
                        }
                        catch (Exception fileEx)
                        {
                            rec.IsSuccess = false;
                            rec.ErrorMessage = fileEx.Message;
                            EnqueueLog($"[ОШИБКА] {fileName} -> {fileEx.Message}", LogSeverity.Error);
                        }
                        finally
                        {
                            rec.ProcessingTime = DateTime.Now - started;
                            results.Add(rec);
                            SettingsAndLogStore.AppendLog(logPath, rec);
                            _processedFilesCount = i + 1;
                        }
                    }
                });

                _isProcessing = false;
                StopProcessingTimer();

                int successCount = results.Count(r => r.IsSuccess);
                int errorCount = results.Count(r => !r.IsSuccess);
                int skippedCount = filesSnapshot.Count - results.Count;
                int totalSigns = results.Sum(r => r.SignaturesPlaced);
                bool wasCancelled = token.IsCancellationRequested;
                TimeSpan totalElapsed = _stopwatch.Elapsed;

                PbProgress.Value = _processedFilesCount;
                LblProgressCounter.Text = $"Обработано файлов: {_processedFilesCount} из {filesSnapshot.Count} (проставлено подписей: {totalSigns})";
                LblCurrentFile.Text = wasCancelled
                    ? "Текущий файл: Обработка прервана пользователем."
                    : "Текущий файл: Обработка завершена.";

                EnqueueLog("--------------------------------------------------");
                EnqueueLog($"Завершено! Успешно PDF: {successCount} | Подписей: {totalSigns} | Ошибок: {errorCount} | Пропущено: {skippedCount}",
                    errorCount > 0 ? LogSeverity.Warning : LogSeverity.Success);
                EnqueueLog($"Папка результатов: {outFolder}");
                EnqueueLog($"Журнал: {logPath}");
                DrainPendingLogs();

                if (wasCancelled)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Paused, 1.0);
                else if (successCount == 0 && errorCount > 0)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Error, 1.0);
                else if (errorCount > 0)
                    TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Paused, 1.0);
                else
                    TaskbarHelper.ClearProgress(_hwnd);

                TaskbarHelper.FlashIfInactive(_hwnd);
                if (_enableNotifications && !TaskbarHelper.IsForeground(_hwnd))
                {
                    _notifications.ShowCompletion(wasCancelled, totalElapsed, successCount, totalSigns, errorCount, outFolder);
                }

                Func<Task> showSummary = async () =>
                {
                    await ShowSummaryDialogAsync(wasCancelled, totalElapsed, successCount, totalSigns, errorCount, skippedCount, outFolder, logPath);
                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                };

                if (IsWindowMinimized())
                    _pendingDeferredDialog = showSummary;
                else
                    await showSummary();
            }
            catch (Exception ex)
            {
                _isProcessing = false;
                StopProcessingTimer();
                LblCurrentFile.Text = "Текущий файл: Ошибка выполнения.";
                EnqueueLog($"Критическая ошибка: {ex.Message}", LogSeverity.Error);
                DrainPendingLogs();

                TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Error, 1.0);
                TaskbarHelper.FlashIfInactive(_hwnd);
                if (_enableNotifications && !TaskbarHelper.IsForeground(_hwnd))
                    _notifications.ShowError(ex.Message);

                string errMsg = ex.Message;
                Func<Task> showErr = async () =>
                {
                    await ShowSimpleMessageAsync("Ошибка выполнения", errMsg);
                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                };

                if (IsWindowMinimized())
                    _pendingDeferredDialog = showErr;
                else
                    await showErr();
            }
            finally
            {
                _isProcessing = false;
                StopProcessingTimer();
                if (_pendingDeferredDialog == null)
                {
                    TaskbarHelper.StopFlash(_hwnd);
                    TaskbarHelper.ClearProgress(_hwnd);
                }
                SetUiBusyState(false);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _processCts?.Cancel();
            TaskbarHelper.SetProgress(_hwnd, TaskbarProgressState.Paused,
                _totalFilesCount > 0 ? (double)_processedFilesCount / _totalFilesCount : 0.0);
            EnqueueLog("Запрошена остановка. Дождитесь завершения текущего файла...", LogSeverity.Warning);
            DrainPendingLogs();
            BtnCancel.IsEnabled = false;
        }

        private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
        {
            if (LogEntries.Count == 0) return;
            try
            {
                var sb = new StringBuilder();
                foreach (var item in LogEntries)
                    sb.AppendLine(item.FormattedLine);

                var dp = new DataPackage();
                dp.SetText(sb.ToString());
                Clipboard.SetContent(dp);
            }
            catch { }
        }

        private async void BtnAbout_Click(object sender, RoutedEventArgs e)
        {
            await ShowAboutDialogAsync();
        }

        private void StopProcessingTimer()
        {
            if (_stopwatch.IsRunning) _stopwatch.Stop();
            if (_uiSyncTimer.IsRunning) _uiSyncTimer.Stop();
            LblTimer.Text = $"Время: {_stopwatch.Elapsed.ToString(@"hh\:mm\:ss")}";
        }

        private void SetUiBusyState(bool isBusy)
        {
            BtnStart.IsEnabled = !isBusy;
            BtnCancel.IsEnabled = isBusy;
            BtnBrowseSource.IsEnabled = !isBusy;
            BtnBrowseOutput.IsEnabled = !isBusy;
            TxtSourceFolder.IsEnabled = !isBusy;
            TxtOutputFolder.IsEnabled = !isBusy;
            CmbFileFilter.IsEnabled = !isBusy;
            CmbPdfFormRule.IsEnabled = !isBusy;
            CmbPdfColorMode.IsEnabled = !isBusy;
            CmbPdfDpi.IsEnabled = !isBusy;
            ChkSubfolders.IsEnabled = !isBusy;
            BtnTestPdf.IsEnabled = !isBusy;
            CmbProfile.IsEnabled = !isBusy;
            BtnSaveProfile.IsEnabled = !isBusy;
            BtnDeleteProfile.IsEnabled = !isBusy;
            BtnApplyDateAll.IsEnabled = !isBusy;
            BtnTodayDate.IsEnabled = !isBusy;
            TxtBulkDate.IsEnabled = !isBusy;
            CmbFont.IsEnabled = !isBusy;
            NumOffsetX.IsEnabled = !isBusy;
            NumOffsetY.IsEnabled = !isBusy;
            ChkWhiteout.IsEnabled = !isBusy;
            UpdateTopLeftControlsState(isBusy);

            foreach (var ctrl in _rowControls)
            {
                ctrl.ChkEnabled.IsEnabled = !isBusy;
                if (isBusy)
                {
                    ctrl.TxtFio.IsEnabled = false;
                    ctrl.TxtDate.IsEnabled = false;
                    ctrl.BtnPickPng.IsEnabled = false;
                    ctrl.BtnClearPng.IsEnabled = false;
                }
                else
                {
                    UpdateRowEnabledVisual(ctrl);
                }
            }
        }

        // =========================================================================
        // Темизированные ContentDialog-окна (синхронизированы с тёмной/светлой темой)
        // =========================================================================

        private ElementTheme GetEffectiveTheme()
        {
            if (RootGrid.ActualTheme == ElementTheme.Dark || RootGrid.ActualTheme == ElementTheme.Light)
                return RootGrid.ActualTheme;
            return _themeHelper.ResolveEffectiveTheme(_currentThemePref);
        }

        private Brush GetThemeBrush(string key)
        {
            string themeKey = GetEffectiveTheme() == ElementTheme.Dark ? "Dark" : "Light";

            if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out object dictObj) &&
                dictObj is ResourceDictionary themeDict &&
                themeDict.TryGetValue(key, out object themedVal) &&
                themedVal is Brush themedBrush)
            {
                return themedBrush;
            }

            if (Application.Current.Resources.TryGetValue(key, out object fallbackVal) &&
                fallbackVal is Brush fallbackBrush)
            {
                return fallbackBrush;
            }

            return null;
        }

        private async Task<ContentDialogResult> ShowDialogSerializedAsync(Func<ContentDialog> factory)
        {
            if (_isClosed || RootGrid.XamlRoot == null || !RootGrid.XamlRoot.IsHostVisible)
                return ContentDialogResult.None;

            await _dialogLock.WaitAsync();
            try
            {
                if (_isClosed || RootGrid.XamlRoot == null || !RootGrid.XamlRoot.IsHostVisible)
                    return ContentDialogResult.None;

                try { Activate(); } catch { }

                ContentDialog dialog = factory();
                dialog.XamlRoot = RootGrid.XamlRoot;
                dialog.RequestedTheme = GetEffectiveTheme();

                if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object styleObj) && styleObj is Style st)
                    dialog.Style = st;

                return await dialog.ShowAsync();
            }
            catch
            {
                return ContentDialogResult.None;
            }
            finally
            {
                _dialogLock.Release();
            }
        }

        private Task ShowSimpleMessageAsync(string title, string message)
        {
            return ShowDialogSerializedAsync(() => new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "ОК",
                DefaultButton = ContentDialogButton.Close
            });
        }

        private async Task ShowSummaryDialogAsync(
            bool wasCancelled,
            TimeSpan elapsed,
            int successCount,
            int totalSignatures,
            int errorCount,
            int skippedCount,
            string outputFolder,
            string logPath)
        {
            var res = await ShowDialogSerializedAsync(() =>
            {
                var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
                panel.Children.Add(new TextBlock
                {
                    Text = $"Затрачено времени: {elapsed.ToString(@"hh\:mm\:ss")}",
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });

                var statsGrid = new Grid { RowSpacing = 6, ColumnSpacing = 16 };
                statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                void AddStatRow(int rowIdx, string label, string value, string brushKey = null)
                {
                    statsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var tbL = new TextBlock { Text = label };
                    Grid.SetRow(tbL, rowIdx); Grid.SetColumn(tbL, 0);

                    var tbV = new TextBlock
                    {
                        Text = value,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    if (!string.IsNullOrEmpty(brushKey))
                    {
                        Brush b = GetThemeBrush(brushKey);
                        if (b != null) tbV.Foreground = b;
                    }
                    Grid.SetRow(tbV, rowIdx); Grid.SetColumn(tbV, 1);
                    statsGrid.Children.Add(tbL); statsGrid.Children.Add(tbV);
                }

                AddStatRow(0, "Успешно сформировано PDF:", successCount.ToString(), "LogSuccessBrush");
                AddStatRow(1, "Всего проставлено PNG-подписей:", totalSignatures.ToString(), "FoundCountBrush");
                AddStatRow(2, "С ошибками:", errorCount.ToString(), errorCount > 0 ? "LogErrorBrush" : null);
                AddStatRow(3, "Пропущено файлов:", skippedCount.ToString());

                panel.Children.Add(new Border
                {
                    Background = GetThemeBrush("DialogCardBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogCardBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = statsGrid
                });

                panel.Children.Add(new TextBlock
                {
                    Text = $"Папка PDF: {outputFolder}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });
                panel.Children.Add(new TextBlock
                {
                    Text = $"Журнал: {Path.GetFileName(logPath)}",
                    FontSize = 12,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });

                return new ContentDialog
                {
                    Title = wasCancelled ? "Маркировка прервана" : "Маркировка завершена",
                    Content = panel,
                    PrimaryButtonText = "Открыть папку",
                    CloseButtonText = "ОК",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (res == ContentDialogResult.Primary)
                OpenFolderInExplorer(outputFolder);
        }

        private static void OpenFolderInExplorer(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                }
                else if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
            }
            catch { }
        }

        private async Task ShowAboutDialogAsync()
        {
            var asm = Assembly.GetExecutingAssembly();
            string version = asm.GetName().Version?.ToString(3) ?? "1.0.8";
            string author = asm.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "Author")?.Value ?? "Пирогов Е.М.";
            string copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? $"Copyright © 2026 {author}";
            string license = asm.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "License")?.Value ?? "PolyForm Noncommercial 1.0.0";

            var result = await ShowDialogSerializedAsync(() =>
            {
                var root = new StackPanel { Spacing = 12, MinWidth = 440 };

                var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                header.Children.Add(new Image
                {
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/AppLogo.png")),
                    Width = 44, Height = 44, VerticalAlignment = VerticalAlignment.Center
                });
                var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                titleStack.Children.Add(new TextBlock { Text = "KompasPdfSigner", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
                titleStack.Children.Add(new TextBlock
                {
                    Text = "Пакетный экспорт чертежей и спецификаций КОМПАС-3D в PDF с заполнением штампа",
                    FontSize = 12, TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });
                header.Children.Add(titleStack);
                root.Children.Add(header);

                var infoGrid = new Grid { RowSpacing = 6, ColumnSpacing = 12 };
                infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(105) });
                infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                void AddMetaRow(int idx, string key, UIElement val)
                {
                    infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var k = new TextBlock { Text = key, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetRow(k, idx); Grid.SetColumn(k, 0);
                    Grid.SetRow((FrameworkElement)val, idx); Grid.SetColumn((FrameworkElement)val, 1);
                    infoGrid.Children.Add(k); infoGrid.Children.Add(val);
                }

                AddMetaRow(0, "Версия:", new TextBlock { Text = version, VerticalAlignment = VerticalAlignment.Center });
                AddMetaRow(1, "Автор:", new TextBlock { Text = author, VerticalAlignment = VerticalAlignment.Center });
                AddMetaRow(2, "Платформа:", new TextBlock { Text = "КОМПАС-3D v23 (API7) • WinUI 3 • .NET 10 • PDFsharp 6.2", TextWrapping = TextWrapping.Wrap });
                AddMetaRow(3, "Лицензия:", new HyperlinkButton { Content = $"{license} (SPDX онлайн)", NavigateUri = new Uri(LegalTextProvider.SpdxLicenseUrl), Padding = new Thickness(0) });

                root.Children.Add(new Border
                {
                    Background = GetThemeBrush("DialogCardBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogCardBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = infoGrid
                });

                var legalStack = new StackPanel { Spacing = 4 };
                legalStack.Children.Add(new TextBlock { Text = copyright, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
                legalStack.Children.Add(new TextBlock
                {
                    Text = "Бесплатное использование, изучение и модификация разрешены только в личных, учебных и иных некоммерческих целях.",
                    FontSize = 12, TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogSecondaryTextBrush")
                });
                legalStack.Children.Add(new TextBlock
                {
                    Text = "Сторонние компоненты: КОМПАС-3D SDK (ООО «АСКОН»), Microsoft.WindowsAppSDK (MIT), PDFsharp (MIT).",
                    FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush("DialogTertiaryTextBrush")
                });
                root.Children.Add(legalStack);

                return new ContentDialog
                {
                    Title = "О программе",
                    Content = root,
                    PrimaryButtonText = "Текст лицензии (офлайн)...",
                    CloseButtonText = "Закрыть",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (result == ContentDialogResult.Primary)
                await ShowOfflineLicenseDialogAsync();
        }

        private async Task ShowOfflineLicenseDialogAsync()
        {
            string licenseText = LegalTextProvider.GetLicenseText();
            string noticeText = LegalTextProvider.GetNoticeText();
            bool isNoticeSelected = false;

            var res = await ShowDialogSerializedAsync(() =>
            {
                var container = new StackPanel { Spacing = 10, MinWidth = 480 };

                var selectorBar = new SelectorBar();
                var itemLicense = new SelectorBarItem { Text = "Лицензия (LICENSE)", IsSelected = true };
                var itemNotice = new SelectorBarItem { Text = "Сторонние компоненты (NOTICE)" };
                selectorBar.Items.Add(itemLicense);
                selectorBar.Items.Add(itemNotice);

                var tbContent = new TextBlock
                {
                    Text = licenseText,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                };

                var scrollViewer = new ScrollViewer
                {
                    Height = 340,
                    Padding = new Thickness(12),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = tbContent
                };

                selectorBar.SelectionChanged += (s, args) =>
                {
                    isNoticeSelected = ReferenceEquals(s.SelectedItem, itemNotice);
                    tbContent.Text = isNoticeSelected ? noticeText : licenseText;
                    scrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                };

                var border = new Border
                {
                    Background = GetThemeBrush("DialogSurfaceBackgroundBrush"),
                    BorderBrush = GetThemeBrush("DialogSurfaceBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = scrollViewer
                };

                container.Children.Add(selectorBar);
                container.Children.Add(border);

                return new ContentDialog
                {
                    Title = "Лицензия и правовые сведения (офлайн)",
                    Content = container,
                    PrimaryButtonText = "Копировать текст",
                    SecondaryButtonText = "Открыть в SPDX...",
                    CloseButtonText = "Закрыть",
                    DefaultButton = ContentDialogButton.Close
                };
            });

            if (res == ContentDialogResult.Primary)
            {
                try
                {
                    var dp = new DataPackage();
                    dp.SetText(isNoticeSelected ? noticeText : licenseText);
                    Clipboard.SetContent(dp);
                }
                catch { }
            }
            else if (res == ContentDialogResult.Secondary)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(LegalTextProvider.SpdxLicenseUrl) { UseShellExecute = true });
                }
                catch { }
            }
        }
    }
}
