using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Articy.Api;
using Articy.Api.Data;
using Kurisu.VoiceOverTools.Core;
using Microsoft.Win32;

namespace Kurisu.VoiceOverTools
{
    /// <summary>
    /// Export / Import Voice-Overs window. Three tabs share the picked Flow object and folder:
    /// Export, Import by File Names, and Import by Spreadsheet. Preview builds the plan; the Show
    /// bar filters rows by type and the Tick bar toggles checkboxes by type (or All / None / Visible).
    /// </summary>
    public partial class VoiceOverTransferWindow : Window
    {
        private enum TransferMode
        {
            Export,
            ImportByFileNames,
            ImportBySpreadsheet,
        }

        private sealed class LanguageItem
        {
            public string CultureName { get; set; }
            public string Label { get; set; }
            public override string ToString() => Label;
        }

        private const string NoMainLanguage = "(none)";
        private const string UnsetAssetFolderText = "(only needed when importing new assets)";

        private Plugin mPlugin;
        private ObjectProxy mRoot;
        private ObjectProxy mAssetFolder;
        private TransferMode mMode;
        private List<TransferRow> mRows;
        private TransferSettings mPlannedSettings;
        private List<string> mPlannedCultures;
        private SpreadsheetPlan mPlannedSpreadsheet;
        private string mPlannedSpreadsheetCulture;
        private string mLastAutoFolder;
        private bool mInitializing;

        // Visibility filter state (Show bar) and live tick toggle references (Tick bar).
        private readonly HashSet<string> mVisibleTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool mOnlyTextWarnings;
        private readonly Dictionary<string, ToggleButton> mShowToggles = new Dictionary<string, ToggleButton>(StringComparer.OrdinalIgnoreCase);
        private ToggleButton mShowTextWarningsToggle;
        private readonly Dictionary<string, (ToggleButton Button, TextBlock Label)> mTickTypeToggles = new Dictionary<string, (ToggleButton, TextBlock)>(StringComparer.OrdinalIgnoreCase);
        private (ToggleButton Button, TextBlock Label)? mTickWarningsToggle;
        private bool mUpdatingTickUi;

        public VoiceOverTransferWindow()
        {
            InitializeComponent();

            // Articy's modal ShowDialog sometimes opens without focus; activate on Loaded so the
            // first click registers (same workaround as the other windows).
            Loaded += (_, _) =>
            {
                Activate();
                MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            };
        }

        internal void Initialize(Plugin aPlugin, ObjectProxy aRoot, List<ApiLanguageInfo> aLanguages, string aPrimaryCulture)
        {
            mInitializing = true;
            try
            {
                mPlugin = aPlugin;
                SetRoot(aRoot);
                SetAssetFolder(null);

                foreach (var language in aLanguages)
                {
                    LanguagesPanel.Children.Add(new CheckBox
                    {
                        Content = $"{language.DisplayName} ({language.CultureName})",
                        Tag = language.CultureName,
                        IsChecked = true,
                        Margin = new Thickness(0, 0, 14, 0),
                    });
                    SpreadsheetLanguageComboBox.Items.Add(new LanguageItem
                    {
                        CultureName = language.CultureName,
                        Label = $"{language.DisplayName} ({language.CultureName})",
                    });
                }

                if (SpreadsheetLanguageComboBox.Items.Count > 0)
                {
                    var primaryItem = SpreadsheetLanguageComboBox.Items.OfType<LanguageItem>()
                        .FirstOrDefault(i => string.Equals(i.CultureName, aPrimaryCulture, StringComparison.OrdinalIgnoreCase));
                    SpreadsheetLanguageComboBox.SelectedItem = primaryItem ?? SpreadsheetLanguageComboBox.Items[0];
                }

                MainLanguageComboBox.Items.Add(NoMainLanguage);
                foreach (var language in aLanguages)
                    MainLanguageComboBox.Items.Add(language.CultureName);
                MainLanguageComboBox.SelectedItem = aLanguages.Any(l => l.CultureName == aPrimaryCulture) ? aPrimaryCulture : NoMainLanguage;

                for (int i = 0; i <= 6; i++)
                    LevelsComboBox.Items.Add(i);
                LevelsComboBox.SelectedIndex = 0;

                SpeakerComboBox.Items.Add("None");
                SpeakerComboBox.Items.Add("Before the hierarchy");
                SpeakerComboBox.Items.Add("After the hierarchy");
                SpeakerComboBox.SelectedIndex = 0;

                ExistingComboBox.Items.Add("Skip");
                ExistingComboBox.Items.Add("Overwrite");
                ExistingComboBox.SelectedIndex = 0;

                SetMode(TransferMode.Export);
            }
            finally
            {
                mInitializing = false;
            }
        }

        private void SetRoot(ObjectProxy aRoot)
        {
            mRoot = aRoot;
            ObjectTextBlock.Text = Plugin.DescribeObject(aRoot);
            ClearPlan();
        }

        private void SetAssetFolder(ObjectProxy aFolder)
        {
            mAssetFolder = aFolder;
            AssetFolderTextBlock.Text = aFolder != null && aFolder.IsValid
                ? Plugin.DescribeObject(aFolder)
                : UnsetAssetFolderText;
        }

        private void SetMode(TransferMode aMode)
        {
            mMode = aMode;
            ExportModeToggle.IsChecked = aMode == TransferMode.Export;
            ImportModeToggle.IsChecked = aMode == TransferMode.ImportByFileNames;
            SpreadsheetModeToggle.IsChecked = aMode == TransferMode.ImportBySpreadsheet;

            var exportOnly = aMode == TransferMode.Export ? Visibility.Visible : Visibility.Collapsed;
            var nonSpreadsheet = aMode != TransferMode.ImportBySpreadsheet ? Visibility.Visible : Visibility.Collapsed;
            var spreadsheetOnly = aMode == TransferMode.ImportBySpreadsheet ? Visibility.Visible : Visibility.Collapsed;

            SpreadsheetLabel.Visibility = SpreadsheetPanel.Visibility = spreadsheetOnly;
            SpreadsheetLanguageLabel.Visibility = SpreadsheetLanguagePanel.Visibility = spreadsheetOnly;
            AssetFolderLabel.Visibility = AssetFolderPanel.Visibility = spreadsheetOnly;
            SpreadsheetOptionsLabel.Visibility = SpreadsheetOptionsPanel.Visibility = spreadsheetOnly;

            LanguagesLabel.Visibility = LanguagesPanel.Visibility = nonSpreadsheet;
            MainLanguageLabel.Visibility = MainLanguagePanel.Visibility = nonSpreadsheet;

            SplitLabel.Visibility = SplitPanel.Visibility = exportOnly;
            NamesLabel.Visibility = NamesPanel.Visibility = exportOnly;

            ModeHintTextBlock.Text = aMode switch
            {
                TransferMode.Export =>
                    "Copies every voice-over under the object to the folder.",
                TransferMode.ImportByFileNames =>
                    "Pick the folder holding the edited files; subfolders are searched too. Files replace the voice-overs with matching names.",
                _ =>
                    "Pick an articy voice-over spreadsheet (.xlsx or .csv) and the folder holding its audio files. Rows match strictly by LocaId and replace existing assets or import and bind new ones.",
            };
            MainLanguageHint.Text = aMode == TransferMode.ImportByFileNames
                ? "files without a language suffix are matched to this language"
                : "its files lose their _language suffix";
            RunButton.Content = aMode switch
            {
                TransferMode.Export => "Export ticked",
                TransferMode.ImportByFileNames => "Replace ticked",
                _ => "Import ticked",
            };
            ClearPlan();
        }

        private void ClearPlan()
        {
            mRows = null;
            mPlannedSettings = null;
            mPlannedCultures = null;
            mPlannedSpreadsheet = null;
            mPlannedSpreadsheetCulture = null;
            mVisibleTypes.Clear();
            mOnlyTextWarnings = false;
            mShowToggles.Clear();
            mShowTextWarningsToggle = null;
            mTickTypeToggles.Clear();
            mTickWarningsToggle = null;
            if (ShowFilterPanel != null) ShowFilterPanel.Children.Clear();
            if (TickSelectPanel != null) TickSelectPanel.Children.Clear();
            if (FilterPanelBorder != null) FilterPanelBorder.Visibility = Visibility.Collapsed;
            if (LanguageWarningTextBlock != null) LanguageWarningTextBlock.Visibility = Visibility.Collapsed;
            if (SummaryTextBlock != null)
            {
                SummaryTextBlock.Text = "";
                SummaryTextBlock.Visibility = Visibility.Collapsed;
            }
            if (RowsListBox != null) RowsListBox.ItemsSource = null;
            if (FooterTextBlock != null) FooterTextBlock.Text = "";
            if (RunButton != null) RunButton.IsEnabled = false;
        }

        private List<string> ReadCultures()
        {
            return LanguagesPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
        }

        private string ReadSpreadsheetCulture()
        {
            return (SpreadsheetLanguageComboBox.SelectedItem as LanguageItem)?.CultureName;
        }

        private TransferSettings ReadSettings()
        {
            var main = MainLanguageComboBox.SelectedItem as string;
            return new TransferSettings
            {
                Folder = (FolderTextBox.Text ?? "").Trim(),
                MainCulture = main == NoMainLanguage ? null : main,
                StripTag = StripTagCheckBox.IsChecked == true,
                HierarchyLevels = LevelsComboBox.SelectedItem is int levels ? levels : 0,
                Speaker = (SpeakerSplit)Math.Max(0, SpeakerComboBox.SelectedIndex),
                FolderPerLanguage = FolderPerLanguageCheckBox.IsChecked == true,
                Overwrite = ExistingComboBox.SelectedIndex == 1,
            };
        }

        private string Validate(TransferSettings aSettings, List<string> aCultures)
        {
            if (mRoot == null) return "Pick an object first.";
            if (mMode == TransferMode.ImportBySpreadsheet)
            {
                var sheet = (SpreadsheetTextBox.Text ?? "").Trim();
                if (string.IsNullOrEmpty(sheet) || !File.Exists(sheet)) return "Choose an existing .xlsx or .csv spreadsheet.";
                if (string.IsNullOrEmpty(aSettings.Folder) || !Directory.Exists(aSettings.Folder)) return "Choose the folder holding the audio files.";
                if (string.IsNullOrEmpty(ReadSpreadsheetCulture())) return "Choose a target language.";
                return null;
            }

            if (string.IsNullOrEmpty(aSettings.Folder) || !Path.IsPathRooted(aSettings.Folder)) return "Choose a folder.";
            if (mMode == TransferMode.ImportByFileNames && !Directory.Exists(aSettings.Folder)) return "The folder does not exist.";
            if (aCultures.Count == 0) return "Tick at least one language.";
            return null;
        }

        private void Input_Changed(object aSender, TextChangedEventArgs aArgs)
        {
            if (!mInitializing) ClearPlan();
        }

        private void SpreadsheetLanguageComboBox_SelectionChanged(object aSender, SelectionChangedEventArgs aArgs)
        {
            if (!mInitializing) ClearPlan();
        }

        private void OverrideSameAudioCheckBox_Click(object aSender, RoutedEventArgs aArgs)
        {
            if (mRows == null || mMode != TransferMode.ImportBySpreadsheet) return;
            bool tick = OverrideSameAudioCheckBox.IsChecked == true;
            foreach (var row in mRows.Where(r => r.Status == TransferStatus.SameContent && r.Selectable))
                row.Selected = tick;
            RefreshSelectionIndicators();
        }

        private void PickButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            SetRoot(mPlugin.PickObject(mRoot));
        }

        private void PickAssetFolderButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            SetAssetFolder(mPlugin.PickImportAssetFolder(mAssetFolder));
            if (mRows != null)
                FooterTextBlock.Text = BuildFooterHint();
        }

        private void ModeToggle_Click(object aSender, RoutedEventArgs aArgs)
        {
            if (aSender == ExportModeToggle) SetMode(TransferMode.Export);
            else if (aSender == ImportModeToggle) SetMode(TransferMode.ImportByFileNames);
            else SetMode(TransferMode.ImportBySpreadsheet);
        }

        private void BrowseSpreadsheetButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select voice-over mapping spreadsheet",
                Filter = "Spreadsheets (*.xlsx;*.csv)|*.xlsx;*.csv|All files (*.*)|*.*",
            };
            var current = (SpreadsheetTextBox.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(current) && Directory.Exists(Path.GetDirectoryName(current)))
                dialog.InitialDirectory = Path.GetDirectoryName(current);
            else if (Directory.Exists(FolderTextBox.Text))
                dialog.InitialDirectory = FolderTextBox.Text;

            if (dialog.ShowDialog(this) != true)
                return;

            SpreadsheetTextBox.Text = dialog.FileName;
            var dir = Path.GetDirectoryName(dialog.FileName);
            var existingFolder = (FolderTextBox.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(dir) && (string.IsNullOrEmpty(existingFolder) || string.Equals(existingFolder, mLastAutoFolder, StringComparison.OrdinalIgnoreCase)))
            {
                FolderTextBox.Text = dir;
                mLastAutoFolder = dir;
            }

            TryDetectSpreadsheetLanguage(dialog.FileName);
            ClearPlan();
        }

        private void TryDetectSpreadsheetLanguage(string aPath)
        {
            try
            {
                var doc = SpreadsheetReader.Read(aPath);
                if (!string.IsNullOrEmpty(doc.DetectedCulture))
                {
                    SpreadsheetLanguageHint.Text = $"detected from spreadsheet: {doc.DetectedCulture}";
                    var match = SpreadsheetLanguageComboBox.Items.OfType<LanguageItem>()
                        .FirstOrDefault(i => string.Equals(i.CultureName, doc.DetectedCulture, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        SpreadsheetLanguageComboBox.SelectedItem = match;
                }
                else
                {
                    SpreadsheetLanguageHint.Text = "no language detected in spreadsheet header";
                }
            }
            catch (Exception ex)
            {
                SpreadsheetLanguageHint.Text = ex.Message;
            }
        }

        private void BrowseButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            var dialog = new OpenFolderDialog
            {
                Title = mMode == TransferMode.Export ? "Export voice-overs to" : "Folder with the voice-over audio files",
            };
            if (Directory.Exists(FolderTextBox.Text))
                dialog.InitialDirectory = FolderTextBox.Text;
            if (dialog.ShowDialog(this) == true)
            {
                FolderTextBox.Text = dialog.FolderName;
                ClearPlan();
            }
        }

        private void PreviewButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            var settings = ReadSettings();
            var cultures = ReadCultures();
            var problem = Validate(settings, cultures);
            if (problem != null)
            {
                ClearPlan();
                SummaryTextBlock.Text = problem;
                SummaryTextBlock.Visibility = Visibility.Visible;
                return;
            }

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                if (mMode == TransferMode.Export)
                {
                    mRows = mPlugin.PlanExport(mRoot, cultures, settings);
                    mPlannedSpreadsheet = null;
                    mPlannedSpreadsheetCulture = null;
                }
                else if (mMode == TransferMode.ImportByFileNames)
                {
                    mRows = mPlugin.PlanImport(mRoot, cultures, settings);
                    mPlannedSpreadsheet = null;
                    mPlannedSpreadsheetCulture = null;
                }
                else
                {
                    var culture = ReadSpreadsheetCulture();
                    mPlannedSpreadsheet = mPlugin.PlanSpreadsheetImport(
                        mRoot,
                        SpreadsheetTextBox.Text.Trim(),
                        settings.Folder,
                        culture,
                        OverrideSameAudioCheckBox.IsChecked == true);
                    mPlannedSpreadsheetCulture = culture;
                    mRows = mPlannedSpreadsheet.Rows;
                }
                mPlannedSettings = settings;
                mPlannedCultures = cultures;
            }
            catch (Exception ex)
            {
                ClearPlan();
                SummaryTextBlock.Text = "Preview failed: " + ex.Message;
                SummaryTextBlock.Visibility = Visibility.Visible;
                return;
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            RebuildFilterAndSelectionBars(resetVisibility: true);
            FooterTextBlock.Text = BuildFooterHint();
        }

        private void RebuildFilterAndSelectionBars(bool resetVisibility)
        {
            SummaryTextBlock.Visibility = Visibility.Collapsed;
            ShowFilterPanel.Children.Clear();
            TickSelectPanel.Children.Clear();
            mShowToggles.Clear();
            mShowTextWarningsToggle = null;
            mTickTypeToggles.Clear();
            mTickWarningsToggle = null;

            if (mRows == null || mRows.Count == 0)
            {
                FilterPanelBorder.Visibility = Visibility.Collapsed;
                SummaryTextBlock.Text = "Nothing found under the picked object for the selected language(s).";
                SummaryTextBlock.Visibility = Visibility.Visible;
                RowsListBox.ItemsSource = null;
                RunButton.IsEnabled = false;
                return;
            }

            FilterPanelBorder.Visibility = Visibility.Visible;

            if (mMode == TransferMode.ImportBySpreadsheet && !string.IsNullOrEmpty(mPlannedSpreadsheet?.LanguageWarning))
            {
                LanguageWarningTextBlock.Text = "Warning: " + mPlannedSpreadsheet.LanguageWarning;
                LanguageWarningTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                LanguageWarningTextBlock.Visibility = Visibility.Collapsed;
            }

            var groups = mRows
                .GroupBy(r => r.StatusText, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Type: g.Key, Count: g.Count(), Sample: g.First()))
                .ToList();

            if (resetVisibility)
            {
                mVisibleTypes.Clear();
                foreach (var g in groups)
                    mVisibleTypes.Add(g.Type);
                mOnlyTextWarnings = false;
            }
            else
            {
                foreach (var g in groups)
                    mVisibleTypes.Add(g.Type);
            }

            // Bar 1 (Show): All / None + one toggle pill per row type + optional Only text warnings
            ShowFilterPanel.Children.Add(MakeBarButton("All", (_, _) => SetAllShowTypes(true)));
            ShowFilterPanel.Children.Add(MakeBarButton("None", (_, _) => SetAllShowTypes(false), extraRightMargin: 8));

            var toggleStyle = TryFindResource("CategoryToggleStyle") as Style;
            foreach (var g in groups)
            {
                var (glyph, brush) = BadgeFor(g.Sample);
                var toggle = new ToggleButton
                {
                    Style = toggleStyle,
                    IsChecked = mVisibleTypes.Contains(g.Type),
                    Margin = new Thickness(0, 0, 4, 2),
                    Padding = new Thickness(8, 3, 8, 3),
                    Content = MakePillContent(glyph, brush, $"{g.Count} {g.Type}"),
                };
                var typeKey = g.Type;
                toggle.Click += (_, _) =>
                {
                    if (toggle.IsChecked == true) mVisibleTypes.Add(typeKey);
                    else mVisibleTypes.Remove(typeKey);
                    ApplyRowFilter();
                };
                mShowToggles[typeKey] = toggle;
                ShowFilterPanel.Children.Add(toggle);
            }

            int warningCount = mRows.Count(r => r.HasScriptDrift);
            if (warningCount > 0)
            {
                var warnToggle = new ToggleButton
                {
                    Style = toggleStyle,
                    IsChecked = mOnlyTextWarnings,
                    Margin = new Thickness(6, 0, 4, 2),
                    Padding = new Thickness(8, 3, 8, 3),
                    Content = MakePillContent("!", ResolveBrush("WarnBrush"), $"Only text warnings ({warningCount})"),
                };
                warnToggle.Click += (_, _) =>
                {
                    mOnlyTextWarnings = warnToggle.IsChecked == true;
                    ApplyRowFilter();
                };
                mShowTextWarningsToggle = warnToggle;
                ShowFilterPanel.Children.Add(warnToggle);
            }

            // Bar 2 (Tick): All / None / Visible + one toggle per selectable row type
            var selectableGroups = mRows
                .Where(r => r.Selectable)
                .GroupBy(r => r.StatusText, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Type: g.Key, Rows: g.ToList()))
                .ToList();

            if (selectableGroups.Count > 0)
            {
                TickBarGrid.Visibility = Visibility.Visible;
                TickSelectPanel.Children.Add(MakeBarButton("All", (_, _) => SetSelectionForRows(mRows.Where(r => r.Selectable), true)));
                TickSelectPanel.Children.Add(MakeBarButton("None", (_, _) => SetSelectionForRows(mRows.Where(r => r.Selectable), false)));
                TickSelectPanel.Children.Add(MakeBarButton("Visible", (_, _) => SetSelectionForRows(GetVisibleRows().Where(r => r.Selectable), true), extraRightMargin: 8));

                foreach (var g in selectableGroups)
                {
                    var label = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                    var toggle = new ToggleButton
                    {
                        Style = toggleStyle,
                        Margin = new Thickness(0, 0, 4, 2),
                        Padding = new Thickness(8, 3, 8, 3),
                        Content = label,
                    };
                    var typeKey = g.Type;
                    toggle.Click += (_, _) =>
                    {
                        if (mUpdatingTickUi) return;
                        var matches = mRows.Where(r => r.Selectable && string.Equals(r.StatusText, typeKey, StringComparison.OrdinalIgnoreCase)).ToList();
                        bool allSelected = matches.Count > 0 && matches.All(r => r.Selected);
                        SetSelectionForRows(matches, !allSelected);
                    };
                    mTickTypeToggles[typeKey] = (toggle, label);
                    TickSelectPanel.Children.Add(toggle);
                }

                var selectableWarnings = mRows.Where(r => r.Selectable && r.HasScriptDrift).ToList();
                if (selectableWarnings.Count > 0)
                {
                    var warnLabel = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                    var warnToggle = new ToggleButton
                    {
                        Style = toggleStyle,
                        Margin = new Thickness(6, 0, 4, 2),
                        Padding = new Thickness(8, 3, 8, 3),
                        Content = warnLabel,
                    };
                    warnToggle.Click += (_, _) =>
                    {
                        if (mUpdatingTickUi) return;
                        var matches = mRows.Where(r => r.Selectable && r.HasScriptDrift).ToList();
                        bool allSelected = matches.Count > 0 && matches.All(r => r.Selected);
                        SetSelectionForRows(matches, !allSelected);
                    };
                    mTickWarningsToggle = (warnToggle, warnLabel);
                    TickSelectPanel.Children.Add(warnToggle);
                }
            }
            else
            {
                TickBarGrid.Visibility = Visibility.Collapsed;
            }

            ApplyRowFilter();
        }

        private Button MakeBarButton(string aText, RoutedEventHandler aOnClick, double extraRightMargin = 4)
        {
            var btn = new Button
            {
                Content = aText,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, extraRightMargin, 2),
                FontSize = 11,
                Height = 24,
            };
            btn.Click += aOnClick;
            return btn;
        }

        private static StackPanel MakePillContent(string aGlyph, Brush aGlyphBrush, string aLabel)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = aGlyph,
                Foreground = aGlyphBrush,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            sp.Children.Add(new TextBlock
            {
                Text = aLabel,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return sp;
        }

        private (string Glyph, Brush Brush) BadgeFor(TransferRow aRow)
        {
            return aRow.Status switch
            {
                TransferStatus.Ready when aRow.Action == TransferAction.ImportNew => ("+", ResolveBrush("OkBrush")),
                TransferStatus.Ready when aRow.Action == TransferAction.Replace => ("»", ResolveBrush("AccentBrush")),
                TransferStatus.Ready => ("✓", ResolveBrush("OkBrush")),
                TransferStatus.Overwrite => ("»", ResolveBrush("AccentBrush")),
                TransferStatus.SameContent => ("=", ResolveBrush("TextSecondaryBrush")),
                TransferStatus.Unchanged => ("=", ResolveBrush("TextSecondaryBrush")),
                TransferStatus.Exists => ("=", ResolveBrush("TextSecondaryBrush")),
                TransferStatus.Conflict => ("!", ResolveBrush("WarnBrush")),
                TransferStatus.Missing => ("×", ResolveBrush("DangerBrush")),
                TransferStatus.NoMatch => ("?", ResolveBrush("TextSecondaryBrush")),
                TransferStatus.Done => ("✓", ResolveBrush("OkBrush")),
                _ => ("×", ResolveBrush("DangerBrush")),
            };
        }

        private Brush ResolveBrush(string aKey) => TryFindResource(aKey) as Brush ?? Brushes.LightGray;

        private void SetAllShowTypes(bool aVisible)
        {
            mVisibleTypes.Clear();
            foreach (var pair in mShowToggles)
            {
                pair.Value.IsChecked = aVisible;
                if (aVisible) mVisibleTypes.Add(pair.Key);
            }
            if (aVisible && mShowTextWarningsToggle != null)
            {
                mOnlyTextWarnings = false;
                mShowTextWarningsToggle.IsChecked = false;
            }
            ApplyRowFilter();
        }

        private void SetSelectionForRows(IEnumerable<TransferRow> aRows, bool aSelected)
        {
            foreach (var row in aRows)
                if (row.Selectable) row.Selected = aSelected;
            RefreshSelectionIndicators();
        }

        private List<TransferRow> GetVisibleRows()
        {
            if (mRows == null) return new List<TransferRow>();
            return mRows.Where(r =>
                mVisibleTypes.Contains(r.StatusText)
                && (!mOnlyTextWarnings || r.HasScriptDrift)).ToList();
        }

        private void ApplyRowFilter()
        {
            if (mRows == null) return;
            RowsListBox.ItemsSource = GetVisibleRows();
            RefreshSelectionIndicators();
        }

        private void RefreshSelectionIndicators()
        {
            if (mRows == null) return;

            mUpdatingTickUi = true;
            try
            {
                foreach (var pair in mTickTypeToggles)
                {
                    var matches = mRows.Where(r => r.Selectable && string.Equals(r.StatusText, pair.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                    int ticked = matches.Count(r => r.Selected);
                    pair.Value.Label.Text = $"{pair.Key} ({ticked}/{matches.Count})";
                    pair.Value.Button.IsChecked = matches.Count > 0 && ticked == matches.Count;
                }

                if (mTickWarningsToggle.HasValue)
                {
                    var matches = mRows.Where(r => r.Selectable && r.HasScriptDrift).ToList();
                    int ticked = matches.Count(r => r.Selected);
                    mTickWarningsToggle.Value.Label.Text = $"Text warnings ({ticked}/{matches.Count})";
                    mTickWarningsToggle.Value.Button.IsChecked = matches.Count > 0 && ticked == matches.Count;
                }
            }
            finally
            {
                mUpdatingTickUi = false;
            }

            int visibleCount = (RowsListBox.ItemsSource as ICollection<TransferRow>)?.Count ?? 0;
            int applyCount = CountToApply();
            var parts = new List<string> { $"Showing {visibleCount} of {mRows.Count} row(s)" };

            if (mMode == TransferMode.Export)
            {
                parts.Add($"{applyCount} ticked to export");
            }
            else if (mMode == TransferMode.ImportByFileNames)
            {
                parts.Add($"{applyCount} ready to replace");
            }
            else
            {
                var applying = VoiceOverTransferCore.RowsToApply(mRows).ToList();
                int rep = applying.Count(r => r.Action == TransferAction.Replace);
                int imp = applying.Count(r => r.Action == TransferAction.ImportNew);
                var detail = new List<string>();
                if (rep > 0) detail.Add($"{rep} replace");
                if (imp > 0) detail.Add($"{imp} new");
                parts.Add(detail.Count > 0
                    ? $"{applying.Count} ready to apply ({string.Join(", ", detail)})"
                    : "0 ready to apply");
                if (mPlannedSpreadsheet != null && mPlannedSpreadsheet.BlankFilenameRows > 0)
                    parts.Add($"{mPlannedSpreadsheet.BlankFilenameRows} blank row(s) ignored");
            }

            FilterSummaryTextBlock.Text = string.Join(" · ", parts);
            RunButton.IsEnabled = applyCount > 0;
        }

        private int CountToApply()
        {
            if (mRows == null) return 0;
            return mMode == TransferMode.Export
                ? mRows.Count(r => r.Selectable && r.Selected)
                : VoiceOverTransferCore.RowsToApply(mRows).Count();
        }

        private void RowCheckBox_Click(object aSender, RoutedEventArgs aArgs)
        {
            RefreshSelectionIndicators();
        }

        private void RowChoice_SelectionChanged(object aSender, SelectionChangedEventArgs aArgs)
        {
            if (!mInitializing && mRows != null)
                RefreshSelectionIndicators();
        }

        private string BuildFooterHint()
        {
            if (mMode == TransferMode.Export)
                return "Rows that would overwrite an existing file are only ticked when Existing files is set to Overwrite.";
            if (mMode == TransferMode.ImportByFileNames)
                return "Conflicts are never resolved for you: a conflict is applied only if you pick a file in its row.";

            bool hasNew = mRows != null && mRows.Any(r => r.Action == TransferAction.ImportNew && (r.Selectable || r.HasChoices));
            if (hasNew && (mAssetFolder == null || !mAssetFolder.IsValid))
                return "Pick an Asset folder above before importing new voice-over files. Conflicts stay skipped until you pick a file.";
            return "Replace updates existing assets in place; New asset imports into the picked Asset folder and binds; Same audio can be ticked to override.";
        }

        private void RunButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            if (mRows == null || mPlannedSettings == null) return;

            if (mMode == TransferMode.ImportBySpreadsheet)
            {
                RunSpreadsheetApply();
                return;
            }

            var isImport = mMode == TransferMode.ImportByFileNames;
            var count = CountToApply();
            if (count == 0)
            {
                FooterTextBlock.Text = "No rows are ticked.";
                return;
            }

            var question = isImport
                ? $"Replace {count} voice-over file(s) in this project? Work on a copy or have a backup."
                : $"Write {count} file(s) to {mPlannedSettings.Folder}?";
            if (MessageBox.Show(this, question, Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                var (done, failed) = isImport ? mPlugin.RunImport(mPlannedSettings, mRows) : VoiceOverTransferCore.RunExport(mRows);
                FooterTextBlock.Text = (isImport ? $"Replaced {done}" : $"Wrote {done}") + (failed > 0 ? $", {failed} failed (see the rows)." : ".")
                    + (isImport && !string.IsNullOrEmpty(mPlugin.LastImportTiming) ? " " + mPlugin.LastImportTiming : "");
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            RebuildFilterAndSelectionBars(resetVisibility: false);
        }

        private void RunSpreadsheetApply()
        {
            var toApply = VoiceOverTransferCore.RowsToApply(mRows).ToList();
            if (toApply.Count == 0)
            {
                FooterTextBlock.Text = "No rows are ticked.";
                return;
            }

            int replaceCount = toApply.Count(r => r.Action == TransferAction.Replace);
            int newCount = toApply.Count(r => r.Action == TransferAction.ImportNew);

            if (newCount > 0 && (mAssetFolder == null || !mAssetFolder.IsValid))
            {
                FooterTextBlock.Text = $"Pick an Asset folder above to import the {newCount} new voice-over file(s).";
                return;
            }

            var parts = new List<string>();
            if (replaceCount > 0) parts.Add($"{replaceCount} replace existing");
            if (newCount > 0) parts.Add($"{newCount} import as new asset(s) into '{Plugin.DescribeObject(mAssetFolder)}'");

            var question = $"Apply {toApply.Count} voice-over file(s) ({string.Join(", ", parts)})? Work on a copy or have a backup.";
            if (!string.IsNullOrEmpty(mPlannedSpreadsheet?.LanguageWarning))
                question = "Warning: " + mPlannedSpreadsheet.LanguageWarning + "\n\n" + question;

            var icon = !string.IsNullOrEmpty(mPlannedSpreadsheet?.LanguageWarning) ? MessageBoxImage.Warning : MessageBoxImage.Question;
            if (MessageBox.Show(this, question, Title, MessageBoxButton.OKCancel, icon) != MessageBoxResult.OK)
                return;

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                var (replaced, importedNew, failed) = mPlugin.RunSpreadsheetImport(mPlannedSettings.Folder, mRows, mAssetFolder);
                var resultParts = new List<string>();
                if (replaced > 0 || replaceCount > 0) resultParts.Add($"Replaced {replaced}");
                if (importedNew > 0 || newCount > 0) resultParts.Add($"imported {importedNew} new");
                if (failed > 0) resultParts.Add($"{failed} failed (see the rows)");

                FooterTextBlock.Text = string.Join(", ", resultParts) + "."
                    + (!string.IsNullOrEmpty(mPlugin.LastImportTiming) ? " " + mPlugin.LastImportTiming : "");
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            RebuildFilterAndSelectionBars(resetVisibility: false);
        }

        private void CloseButton_Click(object aSender, RoutedEventArgs aArgs)
        {
            Close();
        }
    }
}
