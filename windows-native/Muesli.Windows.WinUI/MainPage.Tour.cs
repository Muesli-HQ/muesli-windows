using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Controls;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI;

public sealed partial class MainPage
{
    private const double SpotlightCornerRadius = 10;
    private const double TallestTourPicture = 245;
    private const double TourPictureShareOfWindow = 0.38;
    private const double TargetNearTop = 0.1;
    private const double TargetCentred = 0.5;
    private const string SettingsRoutePrefix = "settings:";

    private int _tourIndex = -1;
    private bool _tourOfferSettled;
    private bool _tourShadowsCast;
    private FrameworkElement? _tourTarget;
    private TourRect? _drawnSpotlight;
    private Size _drawnTourSize;
    private Size _drawnCalloutSize;

    private static string AppVersion => typeof(MainPage).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static FeatureTourStep CurrentTourStep(int index) => FeatureTourCatalog.Steps[index];

    public void StartFeatureTour()
    {
        if (_tourOfferSettled) BeginTour();
        else OfferFeatureTour();
    }

    private void OfferFeatureTour()
    {
        if (_tourOfferSettled) return;
        _tourOfferSettled = true;
        var settings = App.Settings.Load();
        var offer = FeatureTourPresentation.Choose(settings, AppVersion, FeatureTourCatalog.ReleaseVersion);
        var recorded = FeatureTourPresentation.Record(settings, offer, AppVersion, FeatureTourCatalog.ReleaseVersion);
        if (recorded != settings && !App.Settings.TrySave(_ => recorded)) return;
        if (offer != FeatureTourOffer.None) ShowTourInvitation(offer);
    }

    private static void RecordFirstLaunchVersion()
    {
        var settings = App.Settings.Load();
        if (settings.OnboardingCompleted || settings.FeatureTourLastLaunchedVersion == AppVersion) return;
        App.Settings.TrySave(current => current with { FeatureTourLastLaunchedVersion = AppVersion });
    }

    private void ShowTourInvitation(FeatureTourOffer offer)
    {
        var introduction = offer == FeatureTourOffer.Introduction;
        TourInvitationEyebrow.Text = introduction ? "WELCOME TO MUESLI" : $"MUESLI {FeatureTourCatalog.DisplayVersion}";
        TourInvitationTitle.Text = introduction ? "Want a quick tour of muesli?" : "Want a quick tour of what’s new?";
        TourInvitationBody.Text = introduction
            ? $"See {FeatureTourCatalog.Steps.Count} things muesli can do, in the places where you’ll actually use them. You can replay this later from About."
            : $"See {FeatureTourCatalog.Steps.Count} additions in the places where you’ll actually use them. You can replay this later from About.";
        TourInvitationOverlay.Visibility = Visibility.Visible;
        ApplyTourOverlayChrome();
        DispatcherQueue.TryEnqueue(() => TourInvitationAccept.Focus(FocusState.Programmatic));
    }

    private void TourInvitationAccept_Click(object sender, RoutedEventArgs e)
    {
        TourInvitationOverlay.Visibility = Visibility.Collapsed;
        BeginTour();
    }

    private void TourInvitationSkip_Click(object sender, RoutedEventArgs e) => DismissTourInvitation();

    private void DismissTourInvitation()
    {
        TourInvitationOverlay.Visibility = Visibility.Collapsed;
        FocusSelectedRow();
    }

    private void BeginTour()
    {
        TourInvitationOverlay.Visibility = Visibility.Collapsed;
        LayoutUpdated -= TrackTourTarget;
        LayoutUpdated += TrackTourTarget;
        ShowTourStep(0);
    }

    private void TourNext_Click(object sender, RoutedEventArgs e)
    {
        if (_tourIndex < 0) return;
        if (_tourIndex < FeatureTourCatalog.Steps.Count - 1)
        {
            ShowTourStep(_tourIndex + 1);
            return;
        }

        EndTour();
        NavigateTo(SidebarOrder.Timeline);
    }

    private void TourBack_Click(object sender, RoutedEventArgs e)
    {
        if (_tourIndex > 0) ShowTourStep(_tourIndex - 1);
    }

    private void TourSkip_Click(object sender, RoutedEventArgs e) => EndTour();

    private void TourEscape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (TourInvitationOverlay.Visibility == Visibility.Visible) DismissTourInvitation();
        else if (_tourIndex >= 0) EndTour();
        else return;
        args.Handled = true;
    }

    private void ShowTourStep(int index)
    {
        _tourIndex = index;
        _tourTarget = null;
        _drawnSpotlight = null;
        var step = CurrentTourStep(index);
        var last = index == FeatureTourCatalog.Steps.Count - 1;
        TourIcon.Glyph = step.Glyph;
        TourQuillIcon.Visibility = step.Glyph == FeatureTourCatalog.QuillGlyph ? Visibility.Visible : Visibility.Collapsed;
        TourEyebrow.Text = step.Eyebrow;
        TourTitle.Text = step.Title;
        TourBody.Text = step.Message;
        TourPicture.Height = Math.Min(TallestTourPicture, Navigation.ActualHeight * TourPictureShareOfWindow);
        TourPicture.Show(step.Picture);
        TourProgress.Text = $"{index + 1} of {FeatureTourCatalog.Steps.Count}";
        TourBackButton.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
        TourNextLabel.Text = last ? "Done" : "Next";
        TourNextIcon.Glyph = last ? "\uE73E" : "\uE76C";
        AutomationProperties.SetName(TourNextButton, last ? "Finish the tour" : "Next feature tour step");
        TourOverlay.Visibility = Visibility.Visible;
        ApplyTourOverlayChrome();
        NavigateToTourRoute(step.Route);
        DrawTour(null);
        TourNextButton.Focus(FocusState.Programmatic);
    }

    private void NavigateToTourRoute(string route)
    {
        if (route.StartsWith(SettingsRoutePrefix, StringComparison.Ordinal))
        {
            OpenSettings(route[SettingsRoutePrefix.Length..]);
            return;
        }
        NavigateTo(route);
    }

    private void TrackTourTarget(object? sender, object e)
    {
        if (_tourIndex < 0) return;
        if (_tourTarget is null || !_tourTarget.IsLoaded)
        {
            var step = CurrentTourStep(_tourIndex);
            _tourTarget = FindTourTarget(step.Target);
            _tourTarget?.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = false,
                VerticalAlignmentRatio = step.PreferredEdges[0] == TourCalloutEdge.Below ? TargetNearTop : TargetCentred
            });
        }
        DrawTour(TargetBounds());
    }

    private FrameworkElement? FindTourTarget(string automationId)
    {
        if (automationId == AutomationProperties.GetAutomationId(SearchBox))
            return _compactRail == true ? CollapsedSearchButton : SearchWell;
        return FindByAutomationId(Navigation, automationId) ?? FindByAutomationId(ContentFrame, automationId);
    }

    private static FrameworkElement? FindByAutomationId(DependencyObject root, string automationId)
    {
        if (root is UIElement { Visibility: Visibility.Collapsed }) return null;
        if (root is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } element &&
            AutomationProperties.GetAutomationId(element) == automationId) return element;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindByAutomationId(VisualTreeHelper.GetChild(root, index), automationId) is { } match) return match;
        return null;
    }

    private TourRect? TargetBounds()
    {
        if (_tourTarget is not { IsLoaded: true, ActualWidth: > 0 } target) return null;
        var bounds = target.TransformToVisual(TourOverlay)
            .TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
        var spotlight = new TourRect(bounds.X, bounds.Y, bounds.Width, bounds.Height).Expand(TourCalloutLayout.SpotlightPadding);
        var window = new TourRect(0, 0, TourOverlay.ActualWidth, TourOverlay.ActualHeight);
        return window.Overlap(spotlight) > 0 ? spotlight : null;
    }

    private void DrawTour(TourRect? spotlight)
    {
        var size = new Size(TourOverlay.ActualWidth, TourOverlay.ActualHeight);
        var callout = new Size(TourCard.ActualWidth, TourCard.ActualHeight);
        var unchanged = size == _drawnTourSize && callout == _drawnCalloutSize &&
            (spotlight is { } next && _drawnSpotlight is { } drawn ? next.IsCloseTo(drawn) : spotlight is null && _drawnSpotlight is null);
        if (size.Width <= 0 || callout.Height <= 0 || (unchanged && TourScrim.Data is not null)) return;
        _drawnTourSize = size;
        _drawnCalloutSize = callout;
        _drawnSpotlight = spotlight;

        var scrim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        scrim.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, size.Width, size.Height) });
        TourSpotlight.Visibility = spotlight is null ? Visibility.Collapsed : Visibility.Visible;
        if (spotlight is { } hole)
        {
            scrim.Children.Add(RoundedRectangle(hole, SpotlightCornerRadius));
            TourSpotlight.Width = hole.Width;
            TourSpotlight.Height = hole.Height;
            TourSpotlight.RenderTransform = new TranslateTransform { X = hole.X, Y = hole.Y };
        }
        TourScrim.Data = scrim;

        var place = TourCalloutLayout.Place(
            spotlight, size.Width, size.Height, callout.Width, callout.Height, CurrentTourStep(_tourIndex).PreferredEdges);
        TourCard.RenderTransform = new TranslateTransform { X = Math.Max(0, place.X), Y = Math.Max(0, place.Y) };
    }

    private static PathGeometry RoundedRectangle(TourRect rect, double radius)
    {
        var corner = new Size(radius, radius);
        var figure = new PathFigure { StartPoint = new Point(rect.X + radius, rect.Y), IsClosed = true };
        void Line(double x, double y) => figure.Segments.Add(new LineSegment { Point = new Point(x, y) });
        void Arc(double x, double y) => figure.Segments.Add(
            new ArcSegment { Point = new Point(x, y), Size = corner, SweepDirection = SweepDirection.Clockwise });
        Line(rect.Right - radius, rect.Y);
        Arc(rect.Right, rect.Y + radius);
        Line(rect.Right, rect.Bottom - radius);
        Arc(rect.Right - radius, rect.Bottom);
        Line(rect.X + radius, rect.Bottom);
        Arc(rect.X, rect.Bottom - radius);
        Line(rect.X, rect.Y + radius);
        Arc(rect.X + radius, rect.Y);
        return new PathGeometry { Figures = { figure } };
    }

    private void ApplyTourOverlayChrome()
    {
        CastTourShadows();
        var highContrast = new AccessibilitySettings().HighContrast;
        TourCardShadow.Visibility = TourInvitationShadow.Visibility = highContrast ? Visibility.Collapsed : Visibility.Visible;
        foreach (var card in new[] { TourCardFrame, TourInvitationCard })
        {
            if (highContrast)
            {
                card.BorderThickness = new Thickness(2);
                card.BorderBrush = Brush("MuesliBorderStrongBrush");
                continue;
            }
            card.ClearValue(Border.BorderThicknessProperty);
            card.ClearValue(Border.BorderBrushProperty);
        }

        if (highContrast)
        {
            TourScrim.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            TourInvitationOverlay.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return;
        }
        TourScrim.Fill = Brush("MuesliOverlayBrush");
        TourInvitationOverlay.Background = Brush("MuesliOverlayBrush");
    }

    private void CastTourShadows()
    {
        if (_tourShadowsCast) return;
        _tourShadowsCast = true;
        SoftShadow.Cast(TourSpotlight, ColorWithOpacity(Brush("MuesliAccentBrush").Color, 0.55), 20, 0);
        SoftShadow.Cast(TourCardShadow, ColorWithOpacity(Microsoft.UI.Colors.Black, 0.45), 48, 12);
        SoftShadow.Cast(TourInvitationShadow, ColorWithOpacity(Microsoft.UI.Colors.Black, 0.5), 56, 14);
    }

    private static global::Windows.UI.Color ColorWithOpacity(global::Windows.UI.Color color, double opacity) =>
        global::Windows.UI.Color.FromArgb((byte)(opacity * byte.MaxValue), color.R, color.G, color.B);

    private void EndTour()
    {
        TourPicture.Show(null);
        LayoutUpdated -= TrackTourTarget;
        _tourIndex = -1;
        _tourTarget = null;
        TourOverlay.Visibility = Visibility.Collapsed;
        FocusSelectedRow();
    }

    private void FocusSelectedRow() =>
        VisibleNavItems().FirstOrDefault(IsRowSelected)?.Focus(FocusState.Programmatic);
}
