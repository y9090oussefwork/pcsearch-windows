using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCSearch.App.ViewModels;
using PCSearch.Core.Models;
using PCSearch.App.Localization;

namespace PCSearch.App;

public sealed record FaceChoice(long? FaceId, int Ordinal, FaceBounds Bounds, float Confidence)
{
    public string DisplayName => LocalizationManager.IsRightToLeft ? $"الوجه {Ordinal + 1}" : $"Face {Ordinal + 1}";
    public string ConfidenceText => LocalizationManager.IsRightToLeft
        ? $"تم اكتشافه بثقة {Confidence:P0}"
        : $"Detected with {Confidence:P0} confidence";
}

public partial class FaceSelectionWindow : Window
{
    private BitmapSource? _bitmap;

    public FaceSelectionWindow(string imagePath, IEnumerable<FaceChoice> choices)
    {
        InitializeComponent();
        Choices = new ObservableCollection<FaceChoice>(choices.OrderBy(static item => item.Ordinal));
        SelectedChoice = Choices.FirstOrDefault();
        DataContext = this;
        LoadImage(imagePath);
    }

    public ObservableCollection<FaceChoice> Choices { get; }
    public FaceChoice? SelectedChoice { get; set; }

    private void LoadImage(string imagePath)
    {
        using FileStream stream = new(Path.GetFullPath(imagePath), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 1400;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        _bitmap = bitmap;
        SourceImage.Source = bitmap;
    }

    private void OnImageHostSizeChanged(object sender, SizeChangedEventArgs args) => DrawFaceOverlays();
    private void OnFaceSelectionChanged(object sender, SelectionChangedEventArgs args) => DrawFaceOverlays();

    private void DrawFaceOverlays()
    {
        FaceOverlay.Children.Clear();
        if (_bitmap is null || ImageHost.ActualWidth <= 0 || ImageHost.ActualHeight <= 0)
        {
            return;
        }

        double scale = Math.Min(ImageHost.ActualWidth / _bitmap.PixelWidth, ImageHost.ActualHeight / _bitmap.PixelHeight);
        double renderedWidth = _bitmap.PixelWidth * scale;
        double renderedHeight = _bitmap.PixelHeight * scale;
        double offsetX = (ImageHost.ActualWidth - renderedWidth) / 2;
        double offsetY = (ImageHost.ActualHeight - renderedHeight) / 2;
        foreach (FaceChoice choice in Choices)
        {
            bool selected = ReferenceEquals(choice, SelectedChoice) || choice == SelectedChoice;
            var border = new Border
            {
                Width = Math.Max(16, choice.Bounds.Width * renderedWidth),
                Height = Math.Max(16, choice.Bounds.Height * renderedHeight),
                BorderBrush = (Brush)FindResource(selected ? "AccentBrush" : "SurfaceBrush"),
                BorderThickness = new Thickness(selected ? 3 : 2),
                Background = Brushes.Transparent,
                Tag = choice,
                Cursor = Cursors.Hand,
                ToolTip = choice.DisplayName,
            };
            border.MouseLeftButtonDown += OnOverlayClick;
            Canvas.SetLeft(border, offsetX + choice.Bounds.X * renderedWidth);
            Canvas.SetTop(border, offsetY + choice.Bounds.Y * renderedHeight);
            FaceOverlay.Children.Add(border);

            var label = new Border
            {
                Background = (Brush)FindResource("AccentBrush"),
                Padding = new Thickness(5, 2, 5, 2),
                Child = new TextBlock
                {
                    Text = (choice.Ordinal + 1).ToString(CultureInfo.InvariantCulture),
                    Foreground = (Brush)FindResource("PrimaryTextBrush"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                },
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, offsetX + choice.Bounds.X * renderedWidth);
            Canvas.SetTop(label, Math.Max(offsetY, offsetY + choice.Bounds.Y * renderedHeight - 22));
            FaceOverlay.Children.Add(label);
        }
    }

    private void OnOverlayClick(object sender, MouseButtonEventArgs args)
    {
        if (sender is Border { Tag: FaceChoice choice })
        {
            FacesList.SelectedItem = choice;
            FacesList.ScrollIntoView(choice);
        }
    }

    private void OnFaceDoubleClick(object sender, MouseButtonEventArgs args) => CompleteSelection();
    private void OnChooseClick(object sender, RoutedEventArgs args) => CompleteSelection();

    private void CompleteSelection()
    {
        if (SelectedChoice is null)
        {
            return;
        }

        DialogResult = true;
    }
}
