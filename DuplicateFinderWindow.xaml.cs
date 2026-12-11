using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using DuplicateFinder.Models;
using DuplicateFinder.Services;

namespace DuplicateFinder;

public partial class DuplicateFinderWindow : Window
{
    private sealed record ThreadOption(string Label, int Value);

    private readonly DuplicateFinderService _service = new();
    private ObservableCollection<DuplicateFileItem> _flatItems = new();
    private readonly List<DuplicateGroup> _groups = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _timer;
    private readonly int _autoThreads = Math.Clamp(Environment.ProcessorCount, 2, 8);

    private CancellationTokenSource? _cts;
    private DuplicateScanResult? _lastResult;
    private DuplicateKeepStrategy? _activeKeepStrategy;
    private bool _suppressSelectionStats;

    private static readonly Brush ActiveBtnBg = new SolidColorBrush(Color.FromRgb(9, 105, 218));
    private static readonly Brush ActiveBtnFg = Brushes.White;
    private static readonly Brush InactiveBtnBg = new SolidColorBrush(Color.FromRgb(246, 248, 250));
    private static readonly Brush InactiveBtnFg = new SolidColorBrush(Color.FromRgb(36, 41, 47));
    private static readonly Brush BadgeActiveBg = new SolidColorBrush(Color.FromRgb(221, 244, 255));
    private static readonly Brush BadgeActiveBorder = new SolidColorBrush(Color.FromRgb(9, 105, 218));
    private static readonly Brush BadgeActiveFg = new SolidColorBrush(Color.FromRgb(9, 105, 218));
    private static readonly Brush BadgeCustomBg = new SolidColorBrush(Color.FromRgb(255, 248, 197));
    private static readonly Brush BadgeCustomBorder = new SolidColorBrush(Color.FromRgb(212, 167, 44));
    private static readonly Brush BadgeCustomFg = new SolidColorBrush(Color.FromRgb(154, 103, 0));
    private static readonly Brush BadgeIdleBg = new SolidColorBrush(Color.FromRgb(246, 248, 250));
    private static readonly Brush BadgeIdleBorder = new SolidColorBrush(Color.FromRgb(208, 215, 222));
    private static readonly Brush BadgeIdleFg = new SolidColorBrush(Color.FromRgb(87, 96, 106));
    public DuplicateFinderWindow()
    : this(null, true)
    {
    }
    public DuplicateFinderWindow(string? initialFolder = null, bool includeSubdirectories = true)
    {
        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
            FolderTextBox.Text = initialFolder;

        IncludeSubdirectoriesCheckBox.IsChecked = includeSubdirectories;

        var threadOptions = new List<ThreadOption>
        {
            new($"Auto ({_autoThreads})", _autoThreads),
            new("2", 2),
            new("4", 4),
            new("8", 8),
            new("16", 16)
        };
        ThreadsComboBox.ItemsSource = threadOptions;
        ThreadsComboBox.DisplayMemberPath = nameof(ThreadOption.Label);
        ThreadsComboBox.SelectedIndex = 0;

        DuplicatesGrid.ItemsSource = _flatItems;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            if (_stopwatch.IsRunning)
                ElapsedTextBlock.Text = $"Czas: {_stopwatch.Elapsed:mm\\:ss}";
        };
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Otwarto wybór katalogu.");
        var dialog = new OpenFolderDialog
        {
            Title = "Wybierz folder do wyszukania duplikatów"
        };

        if (!string.IsNullOrWhiteSpace(FolderTextBox.Text) && Directory.Exists(FolderTextBox.Text))
            dialog.InitialDirectory = FolderTextBox.Text;

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            FolderTextBox.Text = dialog.FolderName;
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Kliknięto Skanuj.");
        string folder = FolderTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show(this, "Wybierz istniejący folder do przeskanowania.", "Wyszukiwarka duplikatów", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ClearResults();
        SetBusyState(true);
        _cts = new CancellationTokenSource();
        _stopwatch.Restart();
        _timer.Start();

        int maxThreads = (ThreadsComboBox.SelectedItem as ThreadOption)?.Value ?? _autoThreads;

        var options = new DuplicateScanOptions
        {
            RootFolder = folder,
            IncludeSubdirectories = IncludeSubdirectoriesCheckBox.IsChecked == true,
            OnlyAudioFiles = OnlyAudioFilesCheckBox.IsChecked == true,
            SkipEmptyFiles = SkipEmptyFilesCheckBox.IsChecked == true,
            VerifyByteByByte = VerifyByteByByteCheckBox.IsChecked == true,
            UseHashCache = UseHashCacheCheckBox.IsChecked == true,
            MaxDegreeOfParallelism = maxThreads
        };

        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            StatusTextBlock.Text = p.StageDescription;
            CardScannedText.Text = p.TotalFilesScanned.ToString("N0");

            if (p.TotalCount > 0)
            {
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = p.Percent;
            }
            else
            {
                ScanProgressBar.IsIndeterminate = p.Stage != DuplicateScanStage.Completed;
                if (p.Stage == DuplicateScanStage.Completed)
                    ScanProgressBar.Value = 100;
            }
        });

        using var keepAwake = PowerManagementService.AcquireKeepAwake("wyszukiwanie duplikatów");
        try
        {
            var result = await _service.FindDuplicatesAsync(options, progress, _cts.Token);
            _lastResult = result;
            LoadResult(result);

            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Value = 100;
            StatusTextBlock.Text = result.Groups.Count == 0
                ? $"Zakończono w {result.Elapsed:mm\\:ss}. Brak duplikatów wśród {result.TotalFilesScanned:N0} plików."
                : $"Zakończono w {result.Elapsed:mm\\:ss}. Znaleziono {result.Groups.Count:N0} grup ({result.RedundantFileCount:N0} nadmiarowych kopii, do odzyskania {DuplicateFinderService.FormatFileSize(result.TotalReclaimableBytes)}).";

            AppLogger.Info(
                $"[Duplikaty] UI podsumowanie '{folder}': pliki={result.TotalFilesScanned}, grupy={result.Groups.Count}, " +
                $"nadmiarowe={result.RedundantFileCount}, cacheHits={result.CachePartialHits + result.CacheFullHits}, " +
                $"obliczone={result.ComputedPartialCount + result.ComputedFullCount}, czas={result.Elapsed.TotalSeconds:F2}s.");
        }
        catch (OperationCanceledException)
        {
            ScanProgressBar.IsIndeterminate = false;
            StatusTextBlock.Text = "Skanowanie zostało anulowane przez użytkownika (postęp hashy zapisano w cache).";
            AppLogger.Info("[Duplikaty] Skanowanie anulowane przez użytkownika.");
        }
        catch (Exception ex)
        {
            ScanProgressBar.IsIndeterminate = false;
            StatusTextBlock.Text = $"Błąd skanowania: {ex.Message}";
            AppLogger.Warn($"[Duplikaty] Błąd skanowania: {ex.Message}", ex);
            MessageBox.Show(this, $"Wystąpił błąd podczas wyszukiwania duplikatów:\n{ex.Message}", "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _stopwatch.Stop();
            _timer.Stop();
            ElapsedTextBlock.Text = $"Czas: {_stopwatch.Elapsed:mm\\:ss}";
            SetBusyState(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Żądanie anulowania operacji.");
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusTextBlock.Text = "Zatrzymywanie wątków roboczych i zapisywanie cache…";
    }

    private void ClearResults()
    {
        foreach (var item in _flatItems)
            item.PropertyChanged -= Item_PropertyChanged;

        _flatItems = new ObservableCollection<DuplicateFileItem>();
        DuplicatesGrid.ItemsSource = _flatItems;
        _groups.Clear();
        _lastResult = null;
        _activeKeepStrategy = null;
        UpdateSummaryCards();
    }

    private void LoadResult(DuplicateScanResult result)
    {
        var uiSw = Stopwatch.StartNew();

        foreach (var existing in _flatItems)
            existing.PropertyChanged -= Item_PropertyChanged;

        _groups.Clear();
        _groups.AddRange(result.Groups);

        var allItems = new List<DuplicateFileItem>(result.TotalDuplicateFiles);
        foreach (var group in _groups)
        {
            foreach (var item in group.Files)
            {
                item.PropertyChanged += Item_PropertyChanged;
                allItems.Add(item);
            }
        }

        _flatItems = new ObservableCollection<DuplicateFileItem>(allItems);
        DuplicatesGrid.ItemsSource = _flatItems;
        _activeKeepStrategy = _groups.Count > 0 ? DuplicateKeepStrategy.KeepOldest : null;

        UpdateSummaryCards();
        uiSw.Stop();
        AppLogger.Info($"[Duplikaty] UI LoadResult: wiersze={allItems.Count:N0}, czasUI={uiSw.ElapsedMilliseconds}ms.");
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionStats && e.PropertyName == nameof(DuplicateFileItem.IsMarkedForDeletion))
        {
            _activeKeepStrategy = null;
            UpdateKeepStrategyVisuals();
            UpdateSelectionStats();
        }
    }

    private void UpdateSummaryCards()
    {
        if (_lastResult != null)
        {
            long hits = _lastResult.CachePartialHits + _lastResult.CacheFullHits;
            long computed = _lastResult.ComputedPartialCount + _lastResult.ComputedFullCount;
            CardScannedText.Text = _lastResult.TotalFilesScanned.ToString("N0");
            CardCandidatesText.Text = $"Cache: {hits:N0} | Nowe: {computed:N0} | Rozmiar: {_lastResult.SizeCandidateCount:N0}";
        }
        else
        {
            CardScannedText.Text = "0";
            CardCandidatesText.Text = "Cache: 0 | Nowe: 0";
        }

        int groupCount = _groups.Count;
        int totalFilesInGroups = _groups.Sum(g => g.Files.Count);
        int redundantCount = _groups.Sum(g => Math.Max(0, g.Files.Count - 1));
        long reclaimable = _groups.Sum(g => g.ReclaimableBytes);

        CardGroupsText.Text = groupCount.ToString("N0");
        CardDuplicateFilesText.Text = $"Łącznie plików w grupach: {totalFilesInGroups:N0}";
        CardRedundantText.Text = redundantCount.ToString("N0");
        CardReclaimableText.Text = DuplicateFinderService.FormatFileSize(reclaimable);

        bool hasResults = _flatItems.Count > 0 && _cts == null;
        KeepOldestButton.IsEnabled = hasResults;
        KeepShortestPathButton.IsEnabled = hasResults;
        UncheckAllButton.IsEnabled = hasResults;
        ExportCsvButton.IsEnabled = hasResults;

        UpdateKeepStrategyVisuals();
        UpdateSelectionStats();
    }

    private void UpdateKeepStrategyVisuals()
    {
        bool hasResults = _flatItems.Count > 0;
        bool isOldest = hasResults && _activeKeepStrategy == DuplicateKeepStrategy.KeepOldest;
        bool isShortest = hasResults && _activeKeepStrategy == DuplicateKeepStrategy.KeepShortestPath;

        KeepOldestButton.Content = isOldest ? "● Najstarszy plik" : "○ Najstarszy plik";
        KeepOldestButton.Background = isOldest ? ActiveBtnBg : InactiveBtnBg;
        KeepOldestButton.Foreground = isOldest ? ActiveBtnFg : InactiveBtnFg;
        KeepOldestButton.FontWeight = isOldest ? FontWeights.Bold : FontWeights.Normal;

        KeepShortestPathButton.Content = isShortest ? "● Najkrótsza ścieżka" : "○ Najkrótsza ścieżka";
        KeepShortestPathButton.Background = isShortest ? ActiveBtnBg : InactiveBtnBg;
        KeepShortestPathButton.Foreground = isShortest ? ActiveBtnFg : InactiveBtnFg;
        KeepShortestPathButton.FontWeight = isShortest ? FontWeights.Bold : FontWeights.Normal;

        if (!hasResults)
        {
            ActiveStrategyText.Text = "Tryb: brak wyników";
            ActiveStrategyBadge.Background = BadgeIdleBg;
            ActiveStrategyBadge.BorderBrush = BadgeIdleBorder;
            ActiveStrategyText.Foreground = BadgeIdleFg;
        }
        else if (isOldest)
        {
            ActiveStrategyText.Text = "Tryb: Najstarszy plik";
            ActiveStrategyBadge.Background = BadgeActiveBg;
            ActiveStrategyBadge.BorderBrush = BadgeActiveBorder;
            ActiveStrategyText.Foreground = BadgeActiveFg;
        }
        else if (isShortest)
        {
            ActiveStrategyText.Text = "Tryb: Najkrótsza ścieżka";
            ActiveStrategyBadge.Background = BadgeActiveBg;
            ActiveStrategyBadge.BorderBrush = BadgeActiveBorder;
            ActiveStrategyText.Foreground = BadgeActiveFg;
        }
        else
        {
            ActiveStrategyText.Text = "Tryb: Własny wybór";
            ActiveStrategyBadge.Background = BadgeCustomBg;
            ActiveStrategyBadge.BorderBrush = BadgeCustomBorder;
            ActiveStrategyText.Foreground = BadgeCustomFg;
        }
    }

    private void UpdateSelectionStats()
    {
        int markedCount = 0;
        long markedBytes = 0;
        foreach (var item in _flatItems)
        {
            if (item.IsMarkedForDeletion)
            {
                markedCount++;
                markedBytes += item.FileSize;
            }
        }

        CardMarkedText.Text = $"Zaznaczono do usunięcia: {markedCount:N0}";
        CardSelectedReclaimText.Text = $"Wybrane: {DuplicateFinderService.FormatFileSize(markedBytes)}";
        DeleteMarkedButton.IsEnabled = markedCount > 0 && _cts == null;
        DeletionModeComboBox.IsEnabled = _cts == null;
    }

    private void SetBusyState(bool busy)
    {
        BrowseButton.IsEnabled = !busy;
        ScanButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        IncludeSubdirectoriesCheckBox.IsEnabled = !busy;
        OnlyAudioFilesCheckBox.IsEnabled = !busy;
        SkipEmptyFilesCheckBox.IsEnabled = !busy;
        VerifyByteByByteCheckBox.IsEnabled = !busy;
        UseHashCacheCheckBox.IsEnabled = !busy;
        ThreadsComboBox.IsEnabled = !busy;
        ClearCacheButton.IsEnabled = !busy;
        DeletionModeComboBox.IsEnabled = !busy;
        DuplicatesGrid.IsEnabled = !busy;

        bool hasResults = !busy && _flatItems.Count > 0;
        KeepOldestButton.IsEnabled = hasResults;
        KeepShortestPathButton.IsEnabled = hasResults;
        UncheckAllButton.IsEnabled = hasResults;
        ExportCsvButton.IsEnabled = hasResults;
        DeleteMarkedButton.IsEnabled = hasResults && _flatItems.Any(i => i.IsMarkedForDeletion);
    }

    private void KeepOldestButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Wybrano automatyczne zachowanie najstarszej kopii.");
        _suppressSelectionStats = true;
        try
        {
            DuplicateFinderService.ApplyKeepStrategy(_groups, DuplicateKeepStrategy.KeepOldest);
            _activeKeepStrategy = DuplicateKeepStrategy.KeepOldest;
        }
        finally
        {
            _suppressSelectionStats = false;
        }
        UpdateKeepStrategyVisuals();
        UpdateSelectionStats();
    }

    private void KeepShortestPathButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Wybrano zachowanie kopii o najkrótszej ścieżce.");
        _suppressSelectionStats = true;
        try
        {
            DuplicateFinderService.ApplyKeepStrategy(_groups, DuplicateKeepStrategy.KeepShortestPath);
            _activeKeepStrategy = DuplicateKeepStrategy.KeepShortestPath;
        }
        finally
        {
            _suppressSelectionStats = false;
        }
        UpdateKeepStrategyVisuals();
        UpdateSelectionStats();
    }

    private void UncheckAllButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Odznaczono wszystkie pliki.");
        _suppressSelectionStats = true;
        try
        {
            foreach (var item in _flatItems)
                item.IsMarkedForDeletion = false;
            _activeKeepStrategy = null;
        }
        finally
        {
            _suppressSelectionStats = false;
        }
        UpdateKeepStrategyVisuals();
        UpdateSelectionStats();
    }

    private async void DeleteMarkedButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info($"[UI] Próba usuwania: tryb={(DeletionModeComboBox.SelectedIndex == 1 ? "BEZ KOSZA" : "KOSZ")}; zaznaczone={_flatItems.Count(i => i.IsMarkedForDeletion)}.");
        var toDelete = _flatItems.Where(i => i.IsMarkedForDeletion).ToList();
        if (toDelete.Count == 0) return;

        // Do not allow a user selection that removes every copy in any group.
        if (_groups.Any(g => g.Files.Count > 0 && g.Files.All(f => f.IsMarkedForDeletion)))
        {
            AppLogger.Warn("[OCHRONA] Zablokowano usuwanie wszystkich kopii z grupy.");
            MessageBox.Show(this, "W co najmniej jednej grupie zaznaczono wszystkie kopie. Odznacz plik, który ma zostać zachowany.",
                "Ochrona ostatniej kopii", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool permanent = DeletionModeComboBox.SelectedIndex == 1;
        string mode = permanent ? "TRWALE (BEZ KOSZA)" : "do Kosza Windows";
        long totalBytes = toDelete.Sum(i => i.FileSize);
        var confirm = MessageBox.Show(this,
            $"Wybrano {toDelete.Count:N0} plików ({DuplicateFinderService.FormatFileSize(totalBytes)}) {mode}.\n" +
            (permanent ? "UWAGA: trwałe usunięcie jest NIEODWRACALNE. Nie będzie można odzyskać plików z Kosza.\n" : "") +
            "Każdy plik będzie ponownie sprawdzony względem zachowanej kopii. Kontynuować?",
            permanent ? "Potwierdź TRWAŁE USUNIĘCIE" : "Potwierdź przeniesienie do Kosza",
            MessageBoxButton.YesNo, permanent ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            AppLogger.Info("[UI] Użytkownik odrzucił potwierdzenie usuwania.");
            return;
        }

        // Second explicit confirmation for irreversible deletion.
        if (permanent && MessageBox.Show(this,
            "OSTATECZNE POTWIERDZENIE: usunąć pliki bez Kosza? Tej operacji nie można cofnąć.",
            "Trwałe usuwanie", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes)
        {
            AppLogger.Info("[UI] Użytkownik odrzucił drugie potwierdzenie trwałego usuwania.");
            return;
        }
        AppLogger.Warn($"[USUWANIE] Potwierdzono rozpoczęcie: tryb={mode}, liczba={toDelete.Count}, bajty={totalBytes}.");

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _stopwatch.Restart();
        _timer.Start();
        SetBusyState(true);
        ScanProgressBar.IsIndeterminate = false;
        ScanProgressBar.Value = 0;
        var deleted = new List<DuplicateFileItem>();
        var errors = new List<string>();
        int total = toDelete.Count;
        bool wasCancelled = false;
        IProgress<(int Done, long BytesFreed, string CurrentFile)> deleteProgress =
            new Progress<(int Done, long BytesFreed, string CurrentFile)>(p =>
            {
                double pct = total > 0 ? Math.Min(100, p.Done * 100.0 / total) : 100;
                ScanProgressBar.Value = pct;
                StatusTextBlock.Text = $"{mode}: {p.Done:N0}/{total:N0} ({pct:F0}%) | {p.CurrentFile} | {DuplicateFinderService.FormatFileSize(p.BytesFreed)}";
            });
        using var keepAwake = PowerManagementService.AcquireKeepAwake("bezpieczne usuwanie duplikatów");
        try
        {
            await Task.Run(() =>
            {
                long freed = 0;
                for (int i = 0; i < total; i++)
                {
                    if (ct.IsCancellationRequested) { wasCancelled = true; break; }
                    var item = toDelete[i];
                    var group = _groups.FirstOrDefault(g => g.Files.Contains(item));
                    // The keeper must be outside the deletion selection, and still exist.
                    var keeper = group?.Files.FirstOrDefault(f => !f.IsMarkedForDeletion);
                    string? error = null;
                    if (keeper is null || !SafeDuplicateDeletion.TryDelete(item, keeper, permanent, ct, out error))
                    {
                        string message = $"{item.FilePath}: {error ?? "Brak bezpiecznej kopii do zachowania"}";
                        errors.Add(message);
                        AppLogger.Warn($"[Usuwanie] POMINIĘTO {message}");
                    }
                    else
                    {
                        deleted.Add(item);
                        freed += item.FileSize;
                        AppLogger.Info($"[Usuwanie] {(permanent ? "TRWALE" : "KOSZ")} OK: {item.FilePath}");
                    }
                    deleteProgress.Report((i + 1, freed, item.FileName));
                }
            });
        }
        catch (OperationCanceledException) { wasCancelled = true; }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            AppLogger.Error("[Usuwanie] Nieoczekiwany błąd", ex);
        }
        finally
        {
            _stopwatch.Stop();
            _timer.Stop();
            ElapsedTextBlock.Text = $"Czas: {_stopwatch.Elapsed:mm\\:ss}";
            var deletedSet = new HashSet<DuplicateFileItem>(deleted);
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                var group = _groups[i];
                group.Files.RemoveAll(f => deletedSet.Contains(f));
                if (group.Files.Count < 2) _groups.RemoveAt(i);
                else foreach (var remaining in group.Files) remaining.GroupCopyCount = group.Files.Count;
            }
            foreach (var item in _flatItems) item.PropertyChanged -= Item_PropertyChanged;
            var survivingItems = _groups.SelectMany(g => g.Files).ToList();
            foreach (var item in survivingItems) item.PropertyChanged += Item_PropertyChanged;
            _flatItems = new ObservableCollection<DuplicateFileItem>(survivingItems);
            DuplicatesGrid.ItemsSource = _flatItems;
            _cts?.Dispose();
            _cts = null;
            UpdateSummaryCards();
            SetBusyState(false);
        }
        long reclaimedBytes = deleted.Sum(d => d.FileSize);
        AppLogger.Info($"[Usuwanie] Tryb={mode}; usunięto={deleted.Count}/{total}; pominięto={errors.Count}; anulowano={wasCancelled}; bajty={reclaimedBytes}");
        StatusTextBlock.Text = $"{mode}: wykonano {deleted.Count:N0}/{total:N0}, pominięto {errors.Count:N0}, anulowano={wasCancelled}.";
        if (errors.Count > 0)
            MessageBox.Show(this, $"Pominięto {errors.Count} plików. Pierwsze problemy:\n" + string.Join("\n", errors.Take(8)),
                "Raport usuwania", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ExportCsvButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Wybrano eksport CSV.");
        if (_groups.Count == 0)
            return;

        var dialog = new SaveFileDialog
        {
            Title = "Eksportuj listę duplikatów do CSV",
            Filter = "Plik CSV (*.csv)|*.csv",
            FileName = $"Duplikaty_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            DuplicateFinderService.ExportGroupsToCsv(dialog.FileName, _groups);
            StatusTextBlock.Text = $"Wyeksportowano listę duplikatów do: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Nie udało się zapisać pliku CSV:\n{ex.Message}", "Błąd eksportu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Żądanie wyczyszczenia cache.");
        try
        {
            var cache = DuplicateHashCache.LoadOrCreate();
            int count = cache.Count;
            var confirm = MessageBox.Show(
                this,
                $"Czy na pewno wyczyścić dyskowy cache hashy duplikatów ({count:N0} zapisanych plików)?",
                "Czyszczenie cache duplikatów",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;

            cache.Clear();
            StatusTextBlock.Text = $"Wyczyszczono cache duplikatów (usunięto {count:N0} wpisów).";
            AppLogger.Info($"[Duplikaty-Cache] Użytkownik wyczyścił cache ({count} wpisów).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Nie udało się wyczyścić cache:\n{ex.Message}", "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Info("[UI] Żądanie otwarcia pliku w Eksploratorze.");
        if (sender is Button { DataContext: DuplicateFileItem item } && File.Exists(item.FilePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{item.FilePath}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Nie udało się otworzyć Eksploratora:\n{ex.Message}", "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _cts?.Cancel();
        base.OnClosed(e);
    }
}
