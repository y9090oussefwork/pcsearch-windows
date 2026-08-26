using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using PCSearch.App.ViewModels;
using PCSearch.Core.Models;
using PCSearch.Face;
using PCSearch.App.Localization;

namespace PCSearch.App;

public partial class PeopleWindow : Window
{
    private readonly IFaceIndexingService _faces;

    public PeopleWindow(IFaceIndexingService faces)
    {
        InitializeComponent();
        _faces = faces;
        Scopes =
        [
            new(FaceIndexScope.SelectedFolders, L("Selected indexed location", "الموقع المفهرس المحدد")),
            new(FaceIndexScope.AllIndexedImages, L("All indexed images", "كل الصور المفهرسة")),
            new(FaceIndexScope.Off, L("Off", "متوقف")),
        ];
        StatusText = L("Loading local people groups…", "جارٍ تحميل مجموعات الأشخاص المحلية…");
        DataContext = this;
        Loaded += OnLoaded;
    }

    public ObservableCollection<PersonRow> People { get; } = [];
    public ObservableCollection<string> ExcludedFolders { get; } = [];
    public IReadOnlyList<FaceScopeChoice> Scopes { get; }

    public string StatusText
    {
        get => (string)GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    public static readonly DependencyProperty StatusTextProperty = DependencyProperty.Register(
        nameof(StatusText), typeof(string), typeof(PeopleWindow), new PropertyMetadata("Loading local people groups…"));

    public FaceScopeChoice? SelectedScope
    {
        get => (FaceScopeChoice?)GetValue(SelectedScopeProperty);
        set => SetValue(SelectedScopeProperty, value);
    }

    public static readonly DependencyProperty SelectedScopeProperty = DependencyProperty.Register(
        nameof(SelectedScope), typeof(FaceScopeChoice), typeof(PeopleWindow));

    public double MatchThreshold
    {
        get => (double)GetValue(MatchThresholdProperty);
        set => SetValue(MatchThresholdProperty, value);
    }

    public static readonly DependencyProperty MatchThresholdProperty = DependencyProperty.Register(
        nameof(MatchThreshold), typeof(double), typeof(PeopleWindow),
        new PropertyMetadata((double)LocalFaceCapabilities.DefaultSearchThreshold));

    public string? SelectedExcludedFolder
    {
        get => (string?)GetValue(SelectedExcludedFolderProperty);
        set => SetValue(SelectedExcludedFolderProperty, value);
    }

    public static readonly DependencyProperty SelectedExcludedFolderProperty = DependencyProperty.Register(
        nameof(SelectedExcludedFolder), typeof(string), typeof(PeopleWindow));

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        LoadSettings();
        await ReloadAsync(L("People groups are stored only on this PC.", "تُحفظ مجموعات الأشخاص على هذا الجهاز فقط.")).ConfigureAwait(true);
    }

    private async Task ReloadAsync(string readyText)
    {
        try
        {
            IReadOnlyList<PeopleCluster> clusters = await _faces.GetPeopleAsync().ConfigureAwait(true);
            People.Clear();
            foreach (PeopleCluster cluster in clusters)
            {
                People.Add(new PersonRow(cluster));
            }
            StatusText = People.Count == 0
                ? L("No repeated people are grouped yet.", "لم يتم تجميع أشخاص متكررين بعد.")
                : readyText;
        }
        catch (Exception)
        {
            StatusText = L("People groups are temporarily unavailable. Close this window and try again.", "مجموعات الأشخاص غير متاحة مؤقتًا. أغلق هذه النافذة وحاول مرة أخرى.");
        }
    }

    private async void OnRefreshGroupsClick(object sender, RoutedEventArgs args)
    {
        StatusText = L("Refreshing possible groups from the local face index…", "جارٍ تحديث المجموعات المحتملة من فهرس الوجوه المحلي…");
        try
        {
            await _faces.ReclusterPeopleAsync().ConfigureAwait(true);
            await ReloadAsync(L("Possible groups refreshed. Verify each group before adding a name.", "تم تحديث المجموعات المحتملة. تحقّق من كل مجموعة قبل إضافة اسم.")).ConfigureAwait(true);
        }
        catch (Exception)
        {
            StatusText = L("Groups could not be refreshed yet. Let face indexing finish and try again.", "تعذر تحديث المجموعات الآن. انتظر انتهاء فهرسة الوجوه ثم حاول مرة أخرى.");
        }
    }

    private async void OnSaveLabelsClick(object sender, RoutedEventArgs args)
    {
        StatusText = L("Saving names locally…", "جارٍ حفظ الأسماء محليًا…");
        try
        {
            foreach (PersonRow row in People)
            {
                await _faces.SetPersonLabelAsync(row.Id, row.Label).ConfigureAwait(true);
            }
            FaceSettings current = _faces.Settings;
            await _faces.SetSettingsAsync(current with
            {
                Scope = SelectedScope?.Value ?? FaceIndexScope.SelectedFolders,
                ExcludedFolders = ExcludedFolders.ToArray(),
                SearchThreshold = (float)MatchThreshold,
            }).ConfigureAwait(true);
            await ReloadAsync(L("Names and face-search settings saved locally.", "تم حفظ الأسماء وإعدادات البحث عن الوجوه محليًا.")).ConfigureAwait(true);
        }
        catch (Exception)
        {
            StatusText = L("Names could not be saved. Nothing was sent off this PC.", "تعذر حفظ الأسماء. لم يتم إرسال أي شيء خارج هذا الجهاز.");
        }
    }

    private async void OnClearLabelsClick(object sender, RoutedEventArgs args)
    {
        if (MessageBox.Show(this,
                L("Clear every name you added to people groups? Face matches will remain indexed.", "هل تريد مسح كل الأسماء التي أضفتها إلى مجموعات الأشخاص؟ ستظل تطابقات الوجوه مفهرسة."),
                L("Clear local names", "مسح الأسماء المحلية"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        await _faces.ClearPersonLabelsAsync().ConfigureAwait(true);
        await ReloadAsync(L("All locally added names were cleared.", "تم مسح كل الأسماء المضافة محليًا.")).ConfigureAwait(true);
    }

    private async void OnDeleteDataClick(object sender, RoutedEventArgs args)
    {
        if (MessageBox.Show(this,
                L("Turn off Face Search and delete all derived face records, people groups, and names? Your original photos will not be changed. You can explicitly enable Face Search again later.", "هل تريد إيقاف البحث عن الوجوه وحذف كل سجلات الوجوه المشتقة والمجموعات والأسماء؟ لن تتغير صورك الأصلية، ويمكنك تفعيل البحث عن الوجوه لاحقًا."),
                L("Delete local face data", "حذف بيانات الوجوه المحلية"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        StatusText = L("Deleting derived face data…", "جارٍ حذف بيانات الوجوه المشتقة…");
        await _faces.DeleteAllFaceDataAsync().ConfigureAwait(true);
        LoadSettings();
        await ReloadAsync(L("Face Search is off and all derived face data was deleted. Original photos were untouched.", "تم إيقاف البحث عن الوجوه وحذف كل البيانات المشتقة. لم تتغير الصور الأصلية.")).ConfigureAwait(true);
    }

    private void LoadSettings()
    {
        FaceSettings settings = _faces.Settings;
        SelectedScope = Scopes.FirstOrDefault(scope => scope.Value == settings.Scope) ?? Scopes[0];
        MatchThreshold = settings.EffectiveSearchThreshold;
        ExcludedFolders.Clear();
        foreach (string folder in settings.EffectiveExcludedFolders)
        {
            ExcludedFolders.Add(folder);
        }
    }

    private void OnAddExcludedFolderClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = L("Exclude a folder from local face search", "استبعاد مجلد من البحث المحلي عن الوجوه"), Multiselect = false };
        if (picker.ShowDialog(this) == true
            && !ExcludedFolders.Contains(picker.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            ExcludedFolders.Add(Path.GetFullPath(picker.FolderName));
        }
    }

    private void OnRemoveExcludedFolderClick(object sender, RoutedEventArgs args)
    {
        if (SelectedExcludedFolder is string selected)
        {
            ExcludedFolders.Remove(selected);
        }
    }

    private async void OnRebuildIndexClick(object sender, RoutedEventArgs args)
    {
        StatusText = L("Rebuilding the derived face index from local records…", "جارٍ إعادة بناء فهرس الوجوه المشتق من السجلات المحلية…");
        try
        {
            await _faces.RebuildFaceIndexAsync().ConfigureAwait(true);
            StatusText = L("Face index rebuilt. Original photos were untouched.", "تمت إعادة بناء فهرس الوجوه. لم تتغير الصور الأصلية.");
        }
        catch (Exception)
        {
            StatusText = L("The face index could not be rebuilt yet. Try again after indexing finishes.", "تعذرت إعادة بناء فهرس الوجوه الآن. حاول بعد انتهاء الفهرسة.");
        }
    }

    private static string L(string english, string arabic) =>
        LocalizationManager.IsRightToLeft ? arabic : english;
}

public sealed record FaceScopeChoice(FaceIndexScope Value, string Label);

public sealed class PersonRow : ObservableObject
{
    private string _label;

    public PersonRow(PeopleCluster cluster)
    {
        Id = cluster.Id;
        _label = cluster.UserLabel ?? cluster.DisplayName;
        PhotoCount = cluster.PhotoCount;
        FaceCount = cluster.FaceCount;
    }

    public long Id { get; }
    public string Label { get => _label; set => SetProperty(ref _label, value); }
    public int PhotoCount { get; }
    public int FaceCount { get; }
}
