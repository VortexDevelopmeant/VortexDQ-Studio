using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VortexDQStudio.Models;
using Windows.System;
using Windows.UI.Core;
using Windows.UI;
using Windows.Foundation;

namespace VortexDQStudio;

public sealed class SceneCanvasChangedEventArgs(
    IReadOnlyList<StudioSceneLayerConfiguration> layers) : EventArgs
{
    public IReadOnlyList<StudioSceneLayerConfiguration> Layers { get; } = layers;
}

public sealed class SceneLayerAddRequestedEventArgs(string type) : EventArgs
{
    public string Type { get; } = type;
}

public sealed class SceneCanvasEditor : UserControl
{
    private enum GestureMode
    {
        None,
        Move,
        Resize,
        Crop,
        Rotate,
        Pan,
    }

    private enum ResizeHandle
    {
        None,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
        Rotate,
    }

    private sealed record Gesture(
        GestureMode Mode,
        ResizeHandle Handle,
        Point Start,
        List<StudioSceneLayerConfiguration> OriginalLayers,
        double InitialTranslateX,
        double InitialTranslateY,
        double PivotX,
        double PivotY,
        double StartAngle);

    private readonly Grid _root = new();
    private readonly Canvas _canvas = new();
    private readonly CompositeTransform _viewTransform = new();
    private readonly HashSet<string> _selection = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<List<StudioSceneLayerConfiguration>> _undo = new();
    private readonly Stack<List<StudioSceneLayerConfiguration>> _redo = new();
    private List<StudioSceneLayerConfiguration> _layers = [];
    private Gesture? _gesture;
    private int _sceneWidth = 3840;
    private int _sceneHeight = 2160;
    private double _zoom = 1;

    public SceneCanvasEditor()
    {
        _canvas.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        _canvas.RenderTransform = _viewTransform;
        _canvas.IsTabStop = true;
        _canvas.PointerPressed += Canvas_PointerPressed;
        _canvas.PointerMoved += Canvas_PointerMoved;
        _canvas.PointerReleased += Canvas_PointerReleased;
        _canvas.PointerCanceled += Canvas_PointerCanceled;
        _canvas.PointerWheelChanged += Canvas_PointerWheelChanged;
        _canvas.KeyDown += Canvas_KeyDown;
        _canvas.ManipulationMode = ManipulationModes.None;

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = _canvas,
        };
        _root.Children.Add(viewbox);

        var addSource = new Button { Content = "＋ Source" };
        var addMenu = new MenuFlyout();
        foreach (var (type, label) in new[]
        {
            ("webcam", "Webcam"),
            ("guest", "Guest"),
            ("text", "Text"),
            ("symbol", "Symbol"),
            ("image", "Image"),
            ("video", "Video"),
            ("screen", "Screen capture"),
            ("game", "Game/window capture"),
            ("timer", "Timer"),
        })
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => SourceAddRequested?.Invoke(
                this,
                new SceneLayerAddRequestedEventArgs(type));
            addMenu.Items.Add(item);
        }

        addSource.Flyout = addMenu;
        var undo = new Button { Content = "Undo", IsEnabled = false };
        var redo = new Button { Content = "Redo", IsEnabled = false };
        var zoomOut = new Button { Content = "−" };
        var zoomReset = new Button { Content = "100%" };
        var zoomIn = new Button { Content = "+" };
        undo.Click += (_, _) => Undo();
        redo.Click += (_, _) => Redo();
        zoomOut.Click += (_, _) => SetZoom(_zoom - 0.1);
        zoomReset.Click += (_, _) => SetZoom(1);
        zoomIn.Click += (_, _) => SetZoom(_zoom + 0.1);
        ToolTipService.SetToolTip(zoomOut, "Zoom out (mouse wheel also zooms)");
        ToolTipService.SetToolTip(zoomReset, "Reset zoom; drag with middle mouse to pan");
        ToolTipService.SetToolTip(zoomIn, "Zoom in (mouse wheel also zooms)");

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
            Background = new SolidColorBrush(Color.FromArgb(230, 22, 29, 39)),
        };
        toolbar.Children.Add(addSource);
        toolbar.Children.Add(undo);
        toolbar.Children.Add(redo);
        toolbar.Children.Add(zoomOut);
        toolbar.Children.Add(zoomReset);
        toolbar.Children.Add(zoomIn);
        _root.Children.Add(toolbar);
        _undoButton = undo;
        _redoButton = redo;
        Content = _root;
        Visibility = Visibility.Collapsed;
    }

    private readonly Button _undoButton;
    private readonly Button _redoButton;

    public event EventHandler<SceneCanvasChangedEventArgs>? SceneCommitted;
    public event EventHandler<SceneLayerAddRequestedEventArgs>? SourceAddRequested;

    public void LoadScene(
        IReadOnlyList<StudioSceneLayerConfiguration> layers,
        int width,
        int height)
    {
        _layers = layers.Select(Clone).ToList();
        _selection.Clear();
        _sceneWidth = Math.Max(1, width);
        _sceneHeight = Math.Max(1, height);
        _canvas.Width = _sceneWidth;
        _canvas.Height = _sceneHeight;
        _undo.Clear();
        _redo.Clear();
        UpdateHistoryButtons();
        Render();
    }

    public void AddLayer(StudioSceneLayerConfiguration layer)
    {
        PushUndo();
        _layers.Add(Clone(layer));
        _selection.Clear();
        _selection.Add(layer.Id);
        Render();
        Commit();
    }

    public void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        _redo.Push(CloneLayers(_layers));
        _layers = _undo.Pop();
        RetainExistingSelection();
        Render();
        UpdateHistoryButtons();
        Commit();
    }

    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        _undo.Push(CloneLayers(_layers));
        _layers = _redo.Pop();
        RetainExistingSelection();
        Render();
        UpdateHistoryButtons();
        Commit();
    }

    private void Render()
    {
        _canvas.Children.Clear();
        DrawGuides();
        foreach (var layer in _layers)
        {
            var selected = _selection.Contains(layer.Id);
            var border = new Border
            {
                Width = Math.Max(2, _sceneWidth * layer.Width / 1000d),
                Height = Math.Max(2, _sceneHeight * layer.Height / 1000d),
                BorderThickness = new Thickness(selected ? 3 : 1),
                BorderBrush = new SolidColorBrush(selected
                    ? Color.FromArgb(255, 0, 211, 255)
                    : Color.FromArgb(160, 181, 195, 211)),
                Background = new SolidColorBrush(selected
                    ? Color.FromArgb(35, 0, 211, 255)
                    : Color.FromArgb(15, 181, 195, 211)),
                Child = new TextBlock
                {
                    Text = $"{layer.Name}  {layer.Width}×{layer.Height}",
                    Margin = new Thickness(6),
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false,
                },
                IsHitTestVisible = false,
            };
            if (layer.RotationDegrees != 0)
            {
                border.RenderTransform = new RotateTransform { Angle = layer.RotationDegrees };
            }

            Canvas.SetLeft(border, _sceneWidth * layer.X / 1000d);
            Canvas.SetTop(border, _sceneHeight * layer.Y / 1000d);
            _canvas.Children.Add(border);
        }

        if (_selection.Count > 0 && GetSelectionBounds() is { } bounds)
        {
            var rotationHandle = GetHandlePosition(bounds, ResizeHandle.Rotate);
            _canvas.Children.Add(new Line
            {
                X1 = bounds.Left + bounds.Width / 2,
                X2 = rotationHandle.X,
                Y1 = bounds.Top,
                Y2 = rotationHandle.Y,
                Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 211, 255)),
                StrokeThickness = 3,
                IsHitTestVisible = false,
            });
            foreach (var handle in new[]
            {
                ResizeHandle.TopLeft,
                ResizeHandle.TopRight,
                ResizeHandle.BottomLeft,
                ResizeHandle.BottomRight,
                ResizeHandle.Rotate,
            })
            {
                var (x, y) = GetHandlePosition(bounds, handle);
                var dot = new Ellipse
                {
                    Width = 24,
                    Height = 24,
                    Fill = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 150, 210)),
                    StrokeThickness = 4,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(dot, x - dot.Width / 2);
                Canvas.SetTop(dot, y - dot.Height / 2);
                _canvas.Children.Add(dot);
            }
        }
    }

    private void DrawGuides()
    {
        var gridBrush = new SolidColorBrush(Color.FromArgb(32, 180, 200, 220));
        var centerBrush = new SolidColorBrush(Color.FromArgb(120, 0, 211, 255));
        for (var index = 1; index < 10; index++)
        {
            var isCenter = index == 5;
            var brush = isCenter ? centerBrush : gridBrush;
            _canvas.Children.Add(new Line
            {
                X1 = _sceneWidth * index / 10d,
                X2 = _sceneWidth * index / 10d,
                Y1 = 0,
                Y2 = _sceneHeight,
                Stroke = brush,
                StrokeThickness = isCenter ? 3 : 1,
                IsHitTestVisible = false,
            });
            _canvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = _sceneWidth,
                Y1 = _sceneHeight * index / 10d,
                Y2 = _sceneHeight * index / 10d,
                Stroke = brush,
                StrokeThickness = isCenter ? 3 : 1,
                IsHitTestVisible = false,
            });
        }
    }

    private void Canvas_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_canvas);
        if (point.Properties.IsRightButtonPressed)
        {
            var hit = HitTest(point.Position);
            if (hit is not null && !_selection.Contains(hit.Id))
            {
                _selection.Clear();
                _selection.Add(hit.Id);
                Render();
            }

            ShowContextMenu(point.Position);
            args.Handled = true;
            return;
        }

        _canvas.Focus(FocusState.Pointer);
        if (point.Properties.IsMiddleButtonPressed)
        {
            _gesture = new Gesture(
                GestureMode.Pan,
                ResizeHandle.None,
                point.Position,
                [],
                _viewTransform.TranslateX,
                _viewTransform.TranslateY,
                0,
                0,
                0);
            _canvas.CapturePointer(args.Pointer);
            args.Handled = true;
            return;
        }

        var bounds = GetSelectionBounds();
        var handle = bounds is null ? ResizeHandle.None : HitTestHandle(point.Position, bounds.Value);
        var hitLayer = HitTest(point.Position);
        if (hitLayer is null && handle == ResizeHandle.None)
        {
            _selection.Clear();
            Render();
            return;
        }

        var multiSelect = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (hitLayer is not null)
        {
            if (multiSelect)
            {
                if (!_selection.Add(hitLayer.Id))
                {
                    _selection.Remove(hitLayer.Id);
                }
            }
            else if (!_selection.Contains(hitLayer.Id))
            {
                _selection.Clear();
                _selection.Add(hitLayer.Id);
            }
        }

        var mode = handle != ResizeHandle.None
            ? handle == ResizeHandle.Rotate
                ? GestureMode.Rotate
                : IsShiftDown() ? GestureMode.Crop : GestureMode.Resize
            : GestureMode.Move;
        var selectionBounds = GetSelectionBounds();
        var pivotX = selectionBounds is { } currentBounds
            ? currentBounds.X * 1000 / _sceneWidth + currentBounds.Width * 500 / _sceneWidth
            : 0;
        var pivotY = selectionBounds is { } currentBoundsY
            ? currentBoundsY.Y * 1000 / _sceneHeight + currentBoundsY.Height * 500 / _sceneHeight
            : 0;
        var pivotCanvasX = pivotX * _sceneWidth / 1000;
        var pivotCanvasY = pivotY * _sceneHeight / 1000;
        var startAngle = Math.Atan2(
            point.Position.Y - pivotCanvasY,
            point.Position.X - pivotCanvasX);
        _gesture = new Gesture(
            mode,
            handle,
            point.Position,
            CloneLayers(_layers),
            _viewTransform.TranslateX,
            _viewTransform.TranslateY,
            pivotX,
            pivotY,
            startAngle);
        _canvas.CapturePointer(args.Pointer);
        Render();
        args.Handled = true;
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_gesture is not { } gesture)
        {
            return;
        }

        var point = args.GetCurrentPoint(_canvas).Position;
        var deltaX = point.X - gesture.Start.X;
        var deltaY = point.Y - gesture.Start.Y;
        if (gesture.Mode == GestureMode.Pan)
        {
            _viewTransform.TranslateX = gesture.InitialTranslateX + deltaX;
            _viewTransform.TranslateY = gesture.InitialTranslateY + deltaY;
            return;
        }

        var deltaXPermille = (int)Math.Round(deltaX * 1000 / _sceneWidth);
        var deltaYPermille = (int)Math.Round(deltaY * 1000 / _sceneHeight);
        RestoreGestureLayers(gesture);
        if (gesture.Mode == GestureMode.Move)
        {
            MoveSelection(gesture.OriginalLayers, deltaXPermille, deltaYPermille);
        }
        else if (gesture.Mode == GestureMode.Resize)
        {
            ResizeSelection(gesture.OriginalLayers, gesture.Handle, deltaXPermille, deltaYPermille);
        }
        else if (gesture.Mode == GestureMode.Crop)
        {
            CropSelection(gesture.OriginalLayers, gesture.Handle, deltaXPermille, deltaYPermille);
        }
        else if (gesture.Mode == GestureMode.Rotate)
        {
            RotateGroup(gesture, point);
        }

        Render();
        args.Handled = true;
    }

    private void Canvas_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_gesture is not { } gesture)
        {
            return;
        }

        _canvas.ReleasePointerCapture(args.Pointer);
        _gesture = null;
        if (gesture.Mode != GestureMode.Pan
            && !LayersEqual(gesture.OriginalLayers, _layers))
        {
            _undo.Push(gesture.OriginalLayers);
            _redo.Clear();
            UpdateHistoryButtons();
            Commit();
        }

        args.Handled = true;
    }

    private void Canvas_PointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (_gesture is not { } gesture)
        {
            return;
        }

        RestoreGestureLayers(gesture);
        _gesture = null;
        Render();
        args.Handled = true;
    }

    private void Canvas_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        var delta = args.GetCurrentPoint(_canvas).Properties.MouseWheelDelta;
        SetZoom(_zoom + (delta > 0 ? 0.1 : -0.1));
        args.Handled = true;
    }

    private void Canvas_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        var controlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (controlDown && args.Key == VirtualKey.Z)
        {
            Undo();
            args.Handled = true;
        }
        else if (controlDown && args.Key == VirtualKey.Y)
        {
            Redo();
            args.Handled = true;
        }
        else if (controlDown && args.Key == VirtualKey.A)
        {
            _selection.Clear();
            foreach (var layer in _layers)
            {
                _selection.Add(layer.Id);
            }

            Render();
            args.Handled = true;
        }
        else if (args.Key == VirtualKey.Delete && _selection.Count > 0)
        {
            PushUndo();
            _layers.RemoveAll(layer => _selection.Contains(layer.Id));
            _selection.Clear();
            Render();
            Commit();
            args.Handled = true;
        }
        else if (args.Key == VirtualKey.Escape)
        {
            _selection.Clear();
            Render();
            args.Handled = true;
        }
    }

    private void ShowContextMenu(Point point)
    {
        if (_selection.Count == 0)
        {
            return;
        }

        var menu = new MenuFlyout();
        AddMenuItem(menu, "Bring to front", () => MoveToEnd(front: true));
        AddMenuItem(menu, "Bring forward", () => MoveBy(1));
        AddMenuItem(menu, "Send backward", () => MoveBy(-1));
        AddMenuItem(menu, "Send to back", () => MoveToEnd(front: false));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem(menu, "Rotate 15° left", () => RotateSelection(-15));
        AddMenuItem(menu, "Rotate 15° right", () => RotateSelection(15));
        AddMenuItem(menu, "Crop 5% from each edge", CropInset);
        AddMenuItem(menu, "Reset crop and rotation", ResetCropAndRotation);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem(menu, "Delete source", DeleteSelection);
        menu.ShowAt(_canvas, point);
    }

    private static void AddMenuItem(MenuFlyout menu, string label, Action action)
    {
        var item = new MenuFlyoutItem { Text = label };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void MoveSelection(
        IReadOnlyList<StudioSceneLayerConfiguration> original,
        int deltaX,
        int deltaY)
    {
        var selected = original.Where(layer => _selection.Contains(layer.Id)).ToArray();
        if (selected.Length == 0)
        {
            return;
        }

        var left = selected.Min(layer => layer.X);
        var top = selected.Min(layer => layer.Y);
        var right = selected.Max(layer => layer.X + layer.Width);
        var bottom = selected.Max(layer => layer.Y + layer.Height);
        deltaX = SnapDelta(left, deltaX, right, center: (left + right) / 2);
        deltaY = SnapDelta(top, deltaY, bottom, center: (top + bottom) / 2);
        deltaX = Math.Clamp(deltaX, -left, 1000 - right);
        deltaY = Math.Clamp(deltaY, -top, 1000 - bottom);
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            layer.X += deltaX;
            layer.Y += deltaY;
        }
    }

    private static int SnapDelta(int start, int delta, int end, int center)
    {
        var movedStart = start + delta;
        var movedEnd = end + delta;
        var movedCenter = center + delta;
        if (Math.Abs(movedCenter - 500) <= 12)
        {
            return 500 - center;
        }

        if (Math.Abs(movedStart - 500) <= 12)
        {
            return 500 - start;
        }

        if (Math.Abs(movedEnd - 500) <= 12)
        {
            return 500 - end;
        }

        return (int)Math.Round(movedStart / 25d) * 25 - start;
    }

    private void ResizeSelection(
        IReadOnlyList<StudioSceneLayerConfiguration> original,
        ResizeHandle handle,
        int deltaX,
        int deltaY)
    {
        var selected = original.Where(layer => _selection.Contains(layer.Id)).ToArray();
        if (selected.Length == 0)
        {
            return;
        }

        var left = selected.Min(layer => layer.X);
        var top = selected.Min(layer => layer.Y);
        var right = selected.Max(layer => layer.X + layer.Width);
        var bottom = selected.Max(layer => layer.Y + layer.Height);
        var newLeft = handle is ResizeHandle.TopLeft or ResizeHandle.BottomLeft ? left + deltaX : left;
        var newRight = handle is ResizeHandle.TopRight or ResizeHandle.BottomRight ? right + deltaX : right;
        var newTop = handle is ResizeHandle.TopLeft or ResizeHandle.TopRight ? top + deltaY : top;
        var newBottom = handle is ResizeHandle.BottomLeft or ResizeHandle.BottomRight ? bottom + deltaY : bottom;
        newLeft = Math.Clamp(newLeft, 0, right - 10);
        newRight = Math.Clamp(newRight, left + 10, 1000);
        newTop = Math.Clamp(newTop, 0, bottom - 10);
        newBottom = Math.Clamp(newBottom, top + 10, 1000);
        var scaleX = (double)(newRight - newLeft) / (right - left);
        var scaleY = (double)(newBottom - newTop) / (bottom - top);
        var originalById = original.ToDictionary(layer => layer.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            var old = originalById[layer.Id];
            layer.X = Math.Clamp((int)Math.Round(newLeft + (old.X - left) * scaleX), 0, 999);
            layer.Y = Math.Clamp((int)Math.Round(newTop + (old.Y - top) * scaleY), 0, 999);
            layer.Width = Math.Clamp((int)Math.Round(old.Width * scaleX), 1, 1000 - layer.X);
            layer.Height = Math.Clamp((int)Math.Round(old.Height * scaleY), 1, 1000 - layer.Y);
        }
    }

    private void CropSelection(
        IReadOnlyList<StudioSceneLayerConfiguration> original,
        ResizeHandle handle,
        int deltaX,
        int deltaY)
    {
        var originalById = original.ToDictionary(layer => layer.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            var old = originalById[layer.Id];
            layer.CropLeft = old.CropLeft + (handle is ResizeHandle.TopLeft or ResizeHandle.BottomLeft ? deltaX : 0);
            layer.CropRight = old.CropRight - (handle is ResizeHandle.TopRight or ResizeHandle.BottomRight ? deltaX : 0);
            layer.CropTop = old.CropTop + (handle is ResizeHandle.TopLeft or ResizeHandle.TopRight ? deltaY : 0);
            layer.CropBottom = old.CropBottom - (handle is ResizeHandle.BottomLeft or ResizeHandle.BottomRight ? deltaY : 0);
            layer.CropLeft = Math.Clamp(layer.CropLeft, 0, 400);
            layer.CropRight = Math.Clamp(layer.CropRight, 0, 400);
            layer.CropTop = Math.Clamp(layer.CropTop, 0, 400);
            layer.CropBottom = Math.Clamp(layer.CropBottom, 0, 400);
        }
    }

    private void RotateGroup(Gesture gesture, Point point)
    {
        var angle = Math.Atan2(
            point.Y - gesture.PivotY * _sceneHeight / 1000,
            point.X - gesture.PivotX * _sceneWidth / 1000);
        var delta = (angle - gesture.StartAngle) * 180 / Math.PI;
        var radians = delta * Math.PI / 180;
        var cosine = Math.Cos(radians);
        var sine = Math.Sin(radians);
        var originals = gesture.OriginalLayers.ToDictionary(
            layer => layer.Id,
            StringComparer.OrdinalIgnoreCase);
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            var original = originals[layer.Id];
            var centerX = original.X + original.Width / 2d - gesture.PivotX;
            var centerY = original.Y + original.Height / 2d - gesture.PivotY;
            var rotatedX = gesture.PivotX + centerX * cosine - centerY * sine;
            var rotatedY = gesture.PivotY + centerX * sine + centerY * cosine;
            layer.X = Math.Clamp((int)Math.Round(rotatedX - original.Width / 2d), 0, 1000 - original.Width);
            layer.Y = Math.Clamp((int)Math.Round(rotatedY - original.Height / 2d), 0, 1000 - original.Height);
            layer.RotationDegrees = NormalizeRotation((int)Math.Round(original.RotationDegrees + delta));
        }
    }

    private void RotateSelection(int degrees)
    {
        PushUndo();
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            layer.RotationDegrees = NormalizeRotation(layer.RotationDegrees + degrees);
        }

        Render();
        Commit();
    }

    private void CropInset()
    {
        PushUndo();
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            layer.CropLeft = Math.Min(400, layer.CropLeft + 50);
            layer.CropRight = Math.Min(400, layer.CropRight + 50);
            layer.CropTop = Math.Min(400, layer.CropTop + 50);
            layer.CropBottom = Math.Min(400, layer.CropBottom + 50);
        }

        Render();
        Commit();
    }

    private void ResetCropAndRotation()
    {
        PushUndo();
        foreach (var layer in _layers.Where(layer => _selection.Contains(layer.Id)))
        {
            layer.CropLeft = 0;
            layer.CropRight = 0;
            layer.CropTop = 0;
            layer.CropBottom = 0;
            layer.RotationDegrees = 0;
        }

        Render();
        Commit();
    }

    private void MoveBy(int direction)
    {
        PushUndo();
        var indices = _layers
            .Select((layer, index) => (layer, index))
            .Where(item => _selection.Contains(item.layer.Id))
            .Select(item => item.index)
            .ToArray();
        if (indices.Length == 0)
        {
            return;
        }

        if (direction > 0)
        {
            foreach (var index in indices.Reverse())
            {
                if (index < _layers.Count - 1 && !_selection.Contains(_layers[index + 1].Id))
                {
                    (_layers[index], _layers[index + 1]) = (_layers[index + 1], _layers[index]);
                }
            }
        }
        else
        {
            foreach (var index in indices)
            {
                if (index > 0 && !_selection.Contains(_layers[index - 1].Id))
                {
                    (_layers[index], _layers[index - 1]) = (_layers[index - 1], _layers[index]);
                }
            }
        }

        Render();
        Commit();
    }

    private void MoveToEnd(bool front)
    {
        PushUndo();
        var selected = _layers.Where(layer => _selection.Contains(layer.Id)).ToArray();
        _layers.RemoveAll(layer => _selection.Contains(layer.Id));
        if (front)
        {
            _layers.AddRange(selected);
        }
        else
        {
            _layers.InsertRange(0, selected);
        }

        Render();
        Commit();
    }

    private void DeleteSelection()
    {
        PushUndo();
        _layers.RemoveAll(layer => _selection.Contains(layer.Id));
        _selection.Clear();
        Render();
        Commit();
    }

    private StudioSceneLayerConfiguration? HitTest(Point point) =>
        _layers.AsEnumerable().Reverse().FirstOrDefault(layer =>
            point.X >= _sceneWidth * layer.X / 1000d
            && point.X <= _sceneWidth * (layer.X + layer.Width) / 1000d
            && point.Y >= _sceneHeight * layer.Y / 1000d
            && point.Y <= _sceneHeight * (layer.Y + layer.Height) / 1000d);

    private ResizeHandle HitTestHandle(Point point, Rect bounds)
    {
        var radius = Math.Max(18, _sceneWidth * 12 / Math.Max(1, _canvas.ActualWidth));
        foreach (var handle in new[]
        {
            ResizeHandle.TopLeft,
            ResizeHandle.TopRight,
            ResizeHandle.BottomLeft,
            ResizeHandle.BottomRight,
            ResizeHandle.Rotate,
        })
        {
            var (x, y) = GetHandlePosition(bounds, handle);
            if (Math.Abs(point.X - x) <= radius && Math.Abs(point.Y - y) <= radius)
            {
                return handle;
            }
        }

        return ResizeHandle.None;
    }

    private Rect? GetSelectionBounds()
    {
        var selected = _layers.Where(layer => _selection.Contains(layer.Id)).ToArray();
        if (selected.Length == 0)
        {
            return null;
        }

        var left = selected.Min(layer => layer.X) * _sceneWidth / 1000d;
        var top = selected.Min(layer => layer.Y) * _sceneHeight / 1000d;
        var right = selected.Max(layer => layer.X + layer.Width) * _sceneWidth / 1000d;
        var bottom = selected.Max(layer => layer.Y + layer.Height) * _sceneHeight / 1000d;
        return new Rect(left, top, right - left, bottom - top);
    }

    private static (double X, double Y) GetHandlePosition(Rect bounds, ResizeHandle handle) =>
        handle switch
        {
            ResizeHandle.TopLeft => (bounds.Left, bounds.Top),
            ResizeHandle.TopRight => (bounds.Right, bounds.Top),
            ResizeHandle.BottomLeft => (bounds.Left, bounds.Bottom),
            ResizeHandle.BottomRight => (bounds.Right, bounds.Bottom),
            ResizeHandle.Rotate => (bounds.Left + bounds.Width / 2, bounds.Top - 48),
            _ => (0, 0),
        };

    private static int NormalizeRotation(int degrees)
    {
        var normalized = degrees % 360;
        if (normalized > 180)
        {
            normalized -= 360;
        }
        else if (normalized < -180)
        {
            normalized += 360;
        }

        return normalized;
    }

    private void RestoreGestureLayers(Gesture gesture) =>
        _layers = CloneLayers(gesture.OriginalLayers);

    private void PushUndo()
    {
        _undo.Push(CloneLayers(_layers));
        _redo.Clear();
        UpdateHistoryButtons();
    }

    private void Commit() =>
        SceneCommitted?.Invoke(this, new SceneCanvasChangedEventArgs(CloneLayers(_layers)));

    private void UpdateHistoryButtons()
    {
        _undoButton.IsEnabled = _undo.Count > 0;
        _redoButton.IsEnabled = _redo.Count > 0;
    }

    private void RetainExistingSelection() =>
        _selection.RemoveWhere(id => _layers.All(layer =>
            !string.Equals(layer.Id, id, StringComparison.OrdinalIgnoreCase)));

    private static bool IsShiftDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.5, 2.5);
        _viewTransform.ScaleX = _zoom;
        _viewTransform.ScaleY = _zoom;
    }

    private static bool LayersEqual(
        IReadOnlyList<StudioSceneLayerConfiguration> left,
        IReadOnlyList<StudioSceneLayerConfiguration> right) =>
        left.Count == right.Count
        && left.Zip(right).All(pair =>
            pair.First.Id == pair.Second.Id
            && pair.First.X == pair.Second.X
            && pair.First.Y == pair.Second.Y
            && pair.First.Width == pair.Second.Width
            && pair.First.Height == pair.Second.Height
            && pair.First.CropLeft == pair.Second.CropLeft
            && pair.First.CropRight == pair.Second.CropRight
            && pair.First.CropTop == pair.Second.CropTop
            && pair.First.CropBottom == pair.Second.CropBottom
            && pair.First.RotationDegrees == pair.Second.RotationDegrees);

    private static List<StudioSceneLayerConfiguration> CloneLayers(
        IEnumerable<StudioSceneLayerConfiguration> layers) =>
        layers.Select(Clone).ToList();

    private static StudioSceneLayerConfiguration Clone(StudioSceneLayerConfiguration layer) => new()
    {
        Id = layer.Id,
        Type = layer.Type,
        Name = layer.Name,
        X = layer.X,
        Y = layer.Y,
        Width = layer.Width,
        Height = layer.Height,
        RotationDegrees = layer.RotationDegrees,
        CropLeft = layer.CropLeft,
        CropTop = layer.CropTop,
        CropRight = layer.CropRight,
        CropBottom = layer.CropBottom,
        Text = layer.Text,
        SourceName = layer.SourceName,
        ImagePath = layer.ImagePath,
        MediaPath = layer.MediaPath,
        TimerMode = layer.TimerMode,
        DurationSeconds = layer.DurationSeconds,
    };
}
