using System.Windows;
using PCSearch.App.ViewModels;
using PCSearch.App.Localization;

namespace PCSearch.App;

public partial class OrganizerWindow : Window
{
    private readonly OrganizerViewModel _viewModel;

    public OrganizerWindow(OrganizerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeAsync().ConfigureAwait(true);
    }

    private async void OnApplyClick(object sender, RoutedEventArgs args)
    {
        int selected = _viewModel.Suggestions.Count(static item => item.IsSelected && item.IsReady);
        if (selected == 0)
        {
            return;
        }

        MessageBoxResult approval = MessageBox.Show(
            this,
            LocalizationManager.IsRightToLeft
                ? $"هل تريد نقل {selected:N0} ملفات محددة إلى الوجهات الدقيقة الظاهرة في المعاينة؟\n\nلن يستبدل PCSearch ملفًا أو يحذفه أبدًا. تُسجل كل عملية نقل مكتملة ويمكن التراجع عنها بعد التحقق من هوية الملف مرة أخرى.\n\nاختر موافق فقط إذا كنت توافق على عمليات النقل هذه."
                : $"Move {selected:N0} selected files to the exact destinations shown in the preview?\n\nPCSearch will never overwrite or delete a file. Each completed move is written to the operation log and can be undone after its identity is checked again.\n\nChoose OK only if you approve these moves.",
            LocalizationManager.IsRightToLeft ? "تطبيق معاينة التنظيم" : "Apply organizer preview",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (approval == MessageBoxResult.OK)
        {
            await _viewModel.ApplySelectedAsync().ConfigureAwait(true);
        }
    }

    private async void OnUndoClick(object sender, RoutedEventArgs args)
    {
        MessageBoxResult approval = MessageBox.Show(
            this,
            LocalizationManager.IsRightToLeft
                ? "هل تريد استعادة آخر عملية تنظيم مطبقة؟\n\nيتم فحص كل وجهة بحثًا عن تغييرات المحتوى، ويجب أن يظل كل مسار أصلي فارغًا. ستُترك الملفات المتغيرة أو المتعارضة دون لمس.\n\nاختر موافق فقط إذا كنت توافق على هذا التراجع."
                : "Restore the last applied organizer operation?\n\nEvery destination is checked for content changes and every original path must still be empty. Changed or colliding files will remain untouched.\n\nChoose OK only if you approve this undo.",
            LocalizationManager.IsRightToLeft ? "التراجع عن عملية التنظيم" : "Undo organizer operation",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (approval == MessageBoxResult.OK)
        {
            await _viewModel.UndoLatestAsync().ConfigureAwait(true);
        }
    }
}
