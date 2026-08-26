using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Organizer;
using PCSearch.App.Localization;

namespace PCSearch.App.ViewModels;

public sealed class OrganizerViewModel : ObservableObject
{
    private readonly IOrganizerService _organizer;
    private readonly ILogger<OrganizerViewModel> _logger;
    private OrganizerDryRun? _dryRun;
    private OrganizerOperation? _latestUndoable;
    private bool _isBusy;
    private bool _canSelect;
    private string _stageText = L("Ready to analyze", "جاهز للتحليل");
    private string _statusText = L("Analysis is read-only. Nothing moves until you preview, select, and explicitly apply.", "التحليل للقراءة فقط. لن يُنقل شيء حتى تعاين وتختار وتوافق صراحة.");

    public OrganizerViewModel(
        string rootPath,
        IOrganizerService organizer,
        ILogger<OrganizerViewModel> logger)
    {
        RootPath = rootPath;
        _organizer = organizer;
        _logger = logger;
        AnalyzeCommand = new AsyncRelayCommand(AnalyzeAsync, () => !IsBusy);
        DryRunCommand = new AsyncRelayCommand(DryRunAsync, () => !IsBusy && Suggestions.Count > 0 && _dryRun is null);
    }

    public string RootPath { get; }
    public ObservableCollection<OrganizerSuggestionViewModel> Suggestions { get; } = [];
    public AsyncRelayCommand AnalyzeCommand { get; }
    public AsyncRelayCommand DryRunCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommandState();
                OnPropertyChanged(nameof(CanApply));
                OnPropertyChanged(nameof(CanUndo));
            }
        }
    }

    public bool CanSelect { get => _canSelect; private set => SetProperty(ref _canSelect, value); }
    public string StageText { get => _stageText; private set => SetProperty(ref _stageText, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string SelectionText => Suggestions.Count == 0
        ? L("No suggestions", "لا توجد اقتراحات")
        : L(
            $"{Suggestions.Count(static item => item.IsSelected && item.IsReady):N0} of {Suggestions.Count:N0} selected",
            $"تم اختيار {Suggestions.Count(static item => item.IsSelected && item.IsReady):N0} من {Suggestions.Count:N0}");
    public bool CanApply => !IsBusy
        && _dryRun is not null
        && Suggestions.Any(static item => item.IsSelected && item.IsReady);
    public bool CanUndo => !IsBusy && _latestUndoable is not null;
    public string UndoText => _latestUndoable is null
        ? L("No applied operation to undo", "لا توجد عملية مطبقة للتراجع عنها")
        : L(
            $"Last operation · {_latestUndoable.Items.Count(static item => item.Status == OrganizerMoveStatus.Applied):N0} moves · {_latestUndoable.CreatedUtc.ToLocalTime():g}",
            $"آخر عملية · {_latestUndoable.Items.Count(static item => item.Status == OrganizerMoveStatus.Applied):N0} نقل · {_latestUndoable.CreatedUtc.ToLocalTime():g}");

    public async Task InitializeAsync()
    {
        try
        {
            IsBusy = true;
            int recovered = await _organizer.RecoverInterruptedOperationsAsync().ConfigureAwait(true);
            await RefreshHistoryAsync().ConfigureAwait(true);
            if (recovered > 0)
            {
                StatusText = L($"Recovered {recovered:N0} interrupted organizer operation logs. Analyze again before moving files.", $"تمت استعادة {recovered:N0} سجلات لعمليات تنظيم متوقفة. حلّل مرة أخرى قبل نقل الملفات.");
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Organizer history recovery was unavailable");
            StatusText = L("The operation history could not be read. Analysis remains read-only.", "تعذرت قراءة سجل العمليات. سيظل التحليل للقراءة فقط.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<OrganizerExecutionResult?> ApplySelectedAsync()
    {
        if (_dryRun is null)
        {
            return null;
        }

        OrganizerDryRunItem[] selectedItems = _dryRun.Items
            .Where(item => Suggestions.Any(view => ReferenceEquals(view.Suggestion, item.Suggestion) && view.IsSelected && view.IsReady))
            .ToArray();
        if (selectedItems.Length == 0)
        {
            return null;
        }

        IsBusy = true;
        StageText = L("Applying approved moves", "جارٍ تطبيق النقل الموافق عليه");
        StatusText = L("Validating every source and destination again…", "جارٍ التحقق من كل مصدر ووجهة مرة أخرى…");
        try
        {
            OrganizerExecutionResult result = await _organizer.ApplyAsync(
                _dryRun with { Items = selectedItems },
                explicitUserApproval: true).ConfigureAwait(true);
            StatusText = result.FailedCount == 0
                ? L($"Applied {result.AppliedCount:N0} moves. The operation was logged and can be undone.", $"تم تطبيق {result.AppliedCount:N0} عمليات نقل وتسجيلها، ويمكن التراجع عنها.")
                : L($"Applied {result.AppliedCount:N0}; {result.FailedCount:N0} were safely left in place.", $"تم تطبيق {result.AppliedCount:N0}؛ وتُرك {result.FailedCount:N0} بأمان في مكانه.");
            StageText = L("Operation logged", "تم تسجيل العملية");
            CanSelect = false;
            _dryRun = null;
            Suggestions.Clear();

            await RefreshHistoryAsync().ConfigureAwait(true);
            return result;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Organizer apply failed outside an isolated file operation");
            StageText = L("Apply stopped safely", "توقف التطبيق بأمان");
            StatusText = L("No overwrite was allowed. Review the folder, then analyze again.", "لم يُسمح باستبدال أي ملف. راجع المجلد ثم حلّل مرة أخرى.");
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<OrganizerExecutionResult?> UndoLatestAsync()
    {
        if (_latestUndoable is null)
        {
            return null;
        }

        IsBusy = true;
        StageText = L("Validating undo", "جارٍ التحقق من التراجع");
        StatusText = L("Checking every current file before restoring its original path…", "جارٍ فحص كل ملف حالي قبل استعادة مساره الأصلي…");
        try
        {
            OrganizerExecutionResult result = await _organizer.UndoAsync(
                _latestUndoable.OperationId,
                explicitUserApproval: true).ConfigureAwait(true);
            StatusText = result.FailedCount == 0
                ? L($"Restored {result.AppliedCount:N0} files to their original paths.", $"تمت استعادة {result.AppliedCount:N0} ملفات إلى مساراتها الأصلية.")
                : L($"Restored {result.AppliedCount:N0}; {result.FailedCount:N0} changed or colliding files were left untouched.", $"تمت استعادة {result.AppliedCount:N0}؛ وتُرك {result.FailedCount:N0} من الملفات المتغيرة أو المتعارضة دون لمس.");
            StageText = result.FailedCount == 0
                ? L("Undo complete", "اكتمل التراجع")
                : L("Undo partially complete", "اكتمل التراجع جزئيًا");
            Suggestions.Clear();
            _dryRun = null;
            CanSelect = false;
            await RefreshHistoryAsync().ConfigureAwait(true);
            return result;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Organizer undo failed outside an isolated file operation");
            StageText = L("Undo stopped safely", "توقف التراجع بأمان");
            StatusText = L("No existing file was overwritten. Review the operation log and current paths.", "لم يتم استبدال أي ملف موجود. راجع سجل العملية والمسارات الحالية.");
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AnalyzeAsync()
    {
        IsBusy = true;
        StageText = L("Analyzing indexed context", "جارٍ تحليل السياق المفهرس");
        StatusText = L("Reading indexed names and paths; the filesystem is not being changed.", "جارٍ قراءة الأسماء والمسارات المفهرسة؛ لن يتغير نظام الملفات.");
        try
        {
            OrganizerAnalysis analysis = await _organizer.AnalyzeAsync(RootPath).ConfigureAwait(true);
            Suggestions.Clear();
            _dryRun = null;
            CanSelect = false;
            if (!analysis.Safety.IsAllowed)
            {
                StageText = L("Folder protected", "المجلد محمي");
                StatusText = analysis.Safety.Message ?? L("PCSearch will not reorganize this location.", "لن يعيد PCSearch تنظيم هذا الموقع.");
                return;
            }

            foreach (OrganizerSuggestion suggestion in analysis.Suggestions)
            {
                Suggestions.Add(new OrganizerSuggestionViewModel(suggestion, OnSelectionChanged));
            }

            StageText = L("Suggestions ready", "الاقتراحات جاهزة");
            StatusText = Suggestions.Count == 0
                ? L("No strong shared filename context was found. PCSearch will not guess by file type alone.", "لم يتم العثور على سياق مشترك قوي للأسماء. لن يخمّن PCSearch بالاعتماد على نوع الملف فقط.")
                : L($"Found {Suggestions.Count:N0} contextual suggestions. Run the dry check to verify current files and collisions.", $"تم العثور على {Suggestions.Count:N0} اقتراحات سياقية. شغّل الفحص التجريبي للتحقق من الملفات والتعارضات.");
            if (analysis.WasLimited)
            {
                StatusText += L(" Analysis was capped at 5,000 loose files.", " اقتصر التحليل على 5,000 ملف منفصل.");
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Organizer analysis failed");
            StageText = L("Analysis unavailable", "التحليل غير متاح");
            StatusText = L("No files were changed. Confirm the indexed folder is online and try again.", "لم تتغير أي ملفات. تأكد أن المجلد المفهرس متصل ثم حاول مرة أخرى.");
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(SelectionText));
        }
    }

    private async Task DryRunAsync()
    {
        IsBusy = true;
        StageText = L("Running dry check", "جارٍ تشغيل الفحص التجريبي");
        StatusText = L("Verifying source identity and destination availability in a read-only pass…", "جارٍ التحقق من هوية المصدر وتوفر الوجهة في مرور للقراءة فقط…");
        try
        {
            _dryRun = await _organizer.DryRunAsync(
                RootPath,
                Suggestions.Select(static item => item.Suggestion).ToArray()).ConfigureAwait(true);
            foreach (OrganizerSuggestionViewModel view in Suggestions)
            {
                OrganizerDryRunItem result = _dryRun.Items.Single(item => ReferenceEquals(item.Suggestion, view.Suggestion));
                view.SetDryRunResult(result);
            }

            CanSelect = true;
            StageText = L("Preview and choose", "عاين واختر");
            int ready = _dryRun.Items.Count(static item => item.IsReady);
            int blocked = _dryRun.Items.Count - ready;
            StatusText = blocked == 0
                ? L($"{ready:N0} moves are ready. Choose the rows you want, then explicitly apply.", $"هناك {ready:N0} عمليات نقل جاهزة. اختر الصفوف المطلوبة ثم طبّقها صراحة.")
                : L($"{ready:N0} moves are ready; {blocked:N0} changed or colliding items are disabled.", $"هناك {ready:N0} عمليات نقل جاهزة؛ وتم تعطيل {blocked:N0} عناصر متغيرة أو متعارضة.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Organizer dry run failed");
            _dryRun = null;
            StageText = L("Dry check unavailable", "الفحص التجريبي غير متاح");
            StatusText = L("Nothing moved. Analyze again after confirming the folder is online.", "لم يُنقل شيء. حلّل مرة أخرى بعد التأكد أن المجلد متصل.");
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(SelectionText));
            OnPropertyChanged(nameof(CanApply));
        }
    }

    private async Task RefreshHistoryAsync()
    {
        IReadOnlyList<OrganizerOperation> history = await _organizer.GetHistoryAsync(20).ConfigureAwait(true);
        _latestUndoable = history.FirstOrDefault(static operation =>
            operation.Items.Any(static item => item.Status == OrganizerMoveStatus.Applied));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoText));
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(CanApply));
    }

    private void RaiseCommandState()
    {
        AnalyzeCommand.RaiseCanExecuteChanged();
        DryRunCommand.RaiseCanExecuteChanged();
    }

    private static string L(string english, string arabic) =>
        LocalizationManager.IsRightToLeft ? arabic : english;
}

public sealed class OrganizerSuggestionViewModel : ObservableObject
{
    private readonly Action _selectionChanged;
    private bool _isSelected;
    private bool _isReady;
    private bool _canSelect;
    private string _checkText = LocalizationManager.IsRightToLeft ? "لم يُفحص" : "Not checked";

    public OrganizerSuggestionViewModel(OrganizerSuggestion suggestion, Action selectionChanged)
    {
        Suggestion = suggestion;
        _selectionChanged = selectionChanged;
    }

    public OrganizerSuggestion Suggestion { get; }
    public string Name => Suggestion.Candidate.Name;
    public string OriginalPath => Suggestion.Candidate.FullPath;
    public string DestinationPath => Suggestion.DestinationPath;
    public string DestinationCaption => Path.GetRelativePath(Path.GetDirectoryName(Path.GetDirectoryName(Suggestion.DestinationPath)!)!, Suggestion.DestinationPath);
    public string Context => Suggestion.Context;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            bool allowedValue = CanSelect && IsReady && value;
            if (SetProperty(ref _isSelected, allowedValue))
            {
                _selectionChanged();
            }
        }
    }

    public bool IsReady { get => _isReady; private set => SetProperty(ref _isReady, value); }
    public bool CanSelect { get => _canSelect; private set => SetProperty(ref _canSelect, value); }
    public string CheckText { get => _checkText; private set => SetProperty(ref _checkText, value); }

    public void SetDryRunResult(OrganizerDryRunItem result)
    {
        IsReady = result.IsReady;
        CanSelect = result.IsReady;
        CheckText = result.IsReady
            ? (LocalizationManager.IsRightToLeft ? "جاهز · تم التحقق من الهوية" : "Ready · identity verified")
            : result.Message ?? (LocalizationManager.IsRightToLeft ? "أوقفه فحص الأمان" : "Blocked by safety check");
        IsSelected = result.IsReady;
    }
}
