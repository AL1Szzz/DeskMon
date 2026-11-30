using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskMon
{
    /// <summary>
    /// A single sticky note: free text, a Google Keep style checklist, file chips and
    /// images that float freely on a canvas (drag anywhere, resize from the corner,
    /// double-click opens the full picture). The whole note can be locked against
    /// accidental edits and moves.
    /// </summary>
    public partial class StickyNoteWindow : Window
    {
        private static readonly string[] ImageExt =
            { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico" };

        private const string ImageGripXaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
            "TargetType='Thumb'><Path Data='M2,10 L10,2' Stroke='#9CC3CCDA' StrokeThickness='1.3'/></ControlTemplate>";

        private readonly NotesController _owner;
        private readonly ObservableCollection<NoteEntry> _files = new ObservableCollection<NoteEntry>();
        private readonly ObservableCollection<NoteTodo> _todos = new ObservableCollection<NoteTodo>();
        private bool _todoAddOpen;
        private bool _loading = true;

        // one active mouse interaction on the image canvas at a time (mouse is captured)
        private Border _dragView;
        private Point _viewOrigin, _mouseOrigin;

        public NoteData Data { get; }

        public StickyNoteWindow(NotesController owner, NoteData data)
        {
            InitializeComponent();
            _owner = owner;
            Data = data;

            TxtBody.Text = data.Text ?? string.Empty;
            Attachments.ItemsSource = _files;
            Todos.ItemsSource = _todos;
            foreach (var todo in data.Todos) _todos.Add(todo);
            // Items restored from disk are already in data.Items — only build views,
            // never re-add them (that would duplicate on every launch).
            foreach (var item in data.Items)
            {
                var entry = new NoteEntry(item, FullPathOf(item));
                if (item.Kind == "image") AddImageView(entry, null);
                else _files.Add(entry);
            }
            ApplyLock();
            UpdateTodoRows();
            UpdateChipVisibility();
        }

        private static string FullPathOf(NoteItem item) =>
            item.Kind == "image" ? NoteStore.AssetPath(item.Path) : item.Path;

        // ---------------------------------------------------------- lifecycle

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Clamp to the virtual screen so a note saved on a now-detached monitor is visible.
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vr = vl + SystemParameters.VirtualScreenWidth;
            double vb = vt + SystemParameters.VirtualScreenHeight;
            Width = Math.Min(Math.Max(Data.Width, MinWidth), Math.Max(MinWidth, vr - vl - 20));
            Height = Math.Min(Math.Max(Data.Height, MinHeight), Math.Max(MinHeight, vb - vt - 20));
            Left = Math.Min(Math.Max(Data.Left, vl), Math.Max(vl, vr - Width));
            Top = Math.Min(Math.Max(Data.Top, vt), Math.Max(vt, vb - Height));
            _loading = false;

            // The canvas has no real size until layout ran; re-clamp any stale geometry now.
            // A W==0 image on disk was saved before free placement existed: lay those out
            // in a row like the old chip strip instead of stacking them on one spot.
            var views = ImageCanvas.Children.OfType<Border>().ToList();
            for (int i = 0; i < views.Count; i++)
            {
                var d = ((NoteEntry)views[i].Tag).Data;
                if (d.W <= 0)
                {
                    d.X = 8 + i * 190;
                    d.Y = 8;
                }
                else if (i > 0)
                {
                    var d0 = ((NoteEntry)views[0].Tag).Data;
                    if (d.X == d0.X && d.Y == d0.Y) { d.X += 18 * i; d.Y += 18 * i; }
                }
                ClampItem(d);
                Place(views[i], d);
            }
            if (views.Count > 0) _owner.ScheduleSave();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e) => Snapshot();

        private void Snapshot()
        {
            if (_loading) return;
            Data.Left = Left; Data.Top = Top;
            Data.Width = Width; Data.Height = Height;
            Data.Text = TxtBody.Text;
        }

        private void Geometry_Changed(object sender, EventArgs e)
        {
            if (_loading) return;
            Snapshot();
            _owner.ScheduleSave();
        }

        private void Body_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            Data.Text = TxtBody.Text;
            _owner.ScheduleSave();
        }

        // ---------------------------------------------------------- chrome

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (Data.Locked) return;                       // a locked note refuses to move
            if (e.ChangedButton != MouseButton.Left) return;
            // Let the chrome buttons receive their click instead of starting a drag.
            if (IsInside<Button>(e.OriginalSource as DependencyObject)) return;
            try { DragMove(); }
            catch (InvalidOperationException) { }
            Snapshot();
        }

        private static bool IsInside<T>(DependencyObject node) where T : DependencyObject
        {
            while (node != null)
            {
                if (node is T) return true;
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private void Grip_DragDelta(object sender, DragDeltaEventArgs e)
        {
            Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
            Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
        }

        private void Add_Click(object sender, RoutedEventArgs e) => _owner.Add();
        private void Hide_Click(object sender, RoutedEventArgs e) => _owner.Hide(this);

        private void Lock_Click(object sender, RoutedEventArgs e)
        {
            Data.Locked = !Data.Locked;
            ApplyLock();
            _owner.ScheduleSave();
        }

        private void ApplyLock()
        {
            bool locked = Data.Locked;
            TxtBody.IsReadOnly = locked;
            ImageCanvas.IsHitTestVisible = !locked;
            AttachScroll.IsHitTestVisible = !locked;
            TodoScroll.IsHitTestVisible = !locked;
            TodoAddRow.IsHitTestVisible = !locked;
            Grip.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
            TitleText.Text = locked ? "便签 · 已锁定" : "便签";
            LockOpen.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
            LockClosed.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            LockBtn.ToolTip = locked ? "解锁便签" : "锁定便签";
        }

        // ---------------------------------------------------------- checklist

        private void TodoMode_Click(object sender, RoutedEventArgs e)
        {
            _todoAddOpen = !_todoAddOpen;
            UpdateTodoRows();
            if (_todoAddOpen) TodoInput.Focus();
        }

        private void UpdateTodoRows()
        {
            TodoScroll.Visibility = _todos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TodoAddRow.Visibility = _todoAddOpen || _todos.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TodoInput_TextChanged(object sender, TextChangedEventArgs e) =>
            TodoHint.Visibility = TodoInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void TodoInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var text = TodoInput.Text.Trim();
            if (text.Length > 0)
            {
                var todo = new NoteTodo { Text = text };
                Data.Todos.Add(todo);
                _todos.Add(todo);
                UpdateTodoRows();
                _owner.ScheduleSave();
            }
            TodoInput.Clear();
            TodoInput.Focus();
            e.Handled = true;
        }

        private void TodoToggle_Click(object sender, MouseButtonEventArgs e)
        {
            if (!(sender is FrameworkElement box) || !(box.DataContext is NoteTodo todo)) return;
            todo.Done = !todo.Done;
            _owner.ScheduleSave();
        }

        private void TodoRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is NoteTodo todo)) return;
            Data.Todos.Remove(todo);
            _todos.Remove(todo);
            UpdateTodoRows();
            _owner.ScheduleSave();
        }

        // ---------------------------------------------------------- file chips

        private void UpdateChipVisibility() =>
            AttachScroll.Visibility = _files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ChipRemove_Click(object sender, RoutedEventArgs e)
        {
            var entry = (sender as FrameworkElement)?.DataContext as NoteEntry;
            if (entry == null) return;
            _files.Remove(entry);
            Data.Items.Remove(entry.Data);
            UpdateChipVisibility();
            _owner.ScheduleSave();
        }

        private void Chip_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2) return;
            var entry = (sender as FrameworkElement)?.DataContext as NoteEntry;
            if (entry == null) return;
            OpenPath(entry.FullPath);
        }

        private static void OpenPath(string path)
        {
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { /* a stale path should never take the note down */ }
        }

        // ---------------------------------------------------------- free image canvas

        private void AddEntry(NoteEntry entry, Point? dropPoint)
        {
            Data.Items.Add(entry.Data);
            if (entry.Kind == "image") AddImageView(entry, dropPoint);
            else _files.Add(entry);
            UpdateChipVisibility();
            _owner.ScheduleSave();
        }

        private void AddImageView(NoteEntry entry, Point? dropPoint)
        {
            var d = entry.Data;

            var view = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)),
                BorderBrush = (Brush)FindResource("Hairline"),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = Cursors.SizeAll,
                Tag = entry
            };

            var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(3) };
            img.SetBinding(Image.SourceProperty,
                new Binding(nameof(NoteEntry.Thumbnail)) { Source = entry });

            var remove = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("NoteChipRemove"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0),
                ToolTip = "移除"
            };
            remove.Click += (s, e) =>
            {
                Data.Items.Remove(entry.Data);
                ImageCanvas.Children.Remove(view);
                _owner.ScheduleSave();
            };

            var grip = new Thumb
            {
                Width = 16, Height = 16,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 2, 2),
                Cursor = Cursors.SizeNWSE,
                Tag = view,
                Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(ImageGripXaml)
            };
            grip.DragDelta += ImageGrip_DragDelta;

            var content = new Grid();
            content.Children.Add(img);
            content.Children.Add(remove);
            content.Children.Add(grip);
            view.Child = content;

            // drag to move (double-click still opens the picture)
            view.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2) { OpenPath(entry.FullPath); e.Handled = true; return; }
                _dragView = view;
                _viewOrigin = new Point(Canvas.GetLeft(view), Canvas.GetTop(view));
                _mouseOrigin = e.GetPosition(ImageCanvas);
                view.CaptureMouse();
                e.Handled = true;
            };
            view.MouseMove += (s, e) =>
            {
                if (_dragView != view) return;
                var p = e.GetPosition(ImageCanvas);
                d.X = _viewOrigin.X + p.X - _mouseOrigin.X;
                d.Y = _viewOrigin.Y + p.Y - _mouseOrigin.Y;
                ClampItem(d);
                Place(view, d);
                _owner.ScheduleSave();
            };
            view.MouseLeftButtonUp += (s, e) =>
            {
                if (_dragView != view) return;
                _dragView = null;
                view.ReleaseMouseCapture();
            };

            // a fresh image has no stored size (W==0): derive it from the decoded bitmap,
            // centred on the drop point, once decoding finishes off the UI thread
            entry.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName != nameof(NoteEntry.Thumbnail)) return;
                if (entry.Thumbnail == null || d.W > 0) return;
                double w = Math.Min(170, Math.Max(90, entry.Thumbnail.PixelWidth));
                d.W = w;
                d.H = Math.Max(56, entry.Thumbnail.PixelHeight * (w / entry.Thumbnail.PixelWidth));
                if (dropPoint.HasValue)
                {
                    d.X = dropPoint.Value.X - d.W / 2;
                    d.Y = dropPoint.Value.Y - d.H / 2;
                }
                ClampItem(d);
                Place(view, d);
                _owner.ScheduleSave();
            };

            ImageCanvas.Children.Add(view);
            Place(view, d);
        }

        private void ImageGrip_DragDelta(object sender, DragDeltaEventArgs e)
        {
            var view = (Border)((Thumb)sender).Tag;
            var d = ((NoteEntry)view.Tag).Data;
            d.W = Math.Max(48, view.ActualWidth + e.HorizontalChange);
            d.H = Math.Max(40, view.ActualHeight + e.VerticalChange);
            ClampItem(d);
            Place(view, d);
            _owner.ScheduleSave();
        }

        private static void Place(Border view, NoteItem d)
        {
            Canvas.SetLeft(view, d.X);
            Canvas.SetTop(view, d.Y);
            if (d.W > 0) view.Width = d.W;
            if (d.H > 0) view.Height = d.H;
        }

        private void ClampItem(NoteItem d)
        {
            d.W = Math.Max(48, d.W);
            d.H = Math.Max(40, d.H);
            if (ImageCanvas.ActualWidth > 0)
                d.X = Math.Min(Math.Max(0, d.X), Math.Max(0, ImageCanvas.ActualWidth - d.W));
            if (ImageCanvas.ActualHeight > 0)
                d.Y = Math.Min(Math.Max(0, d.Y), Math.Max(0, ImageCanvas.ActualHeight - d.H));
        }

        // ---------------------------------------------------------- drag & paste

        private static bool HasFilesOrBitmap(IDataObject data) =>
            data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent(DataFormats.Bitmap);

        private void Window_DragEnter(object sender, DragEventArgs e) => ShowDropHint(e);
        private void Window_DragOver(object sender, DragEventArgs e) => ShowDropHint(e);

        private void ShowDropHint(DragEventArgs e)
        {
            // Pure text is left to the TextBox so its caret can place the insertion;
            // only files and bitmaps get the full-window highlight.
            if (!HasFilesOrBitmap(e.Data)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            DropOverlay.Visibility = Visibility.Visible;
        }

        private void Window_DragLeave(object sender, DragEventArgs e) =>
            DropOverlay.Visibility = Visibility.Collapsed;

        private void Window_Drop(object sender, DragEventArgs e)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            AddFromDataObject(e.Data, e.GetPosition(ImageCanvas));
            if (HasFilesOrBitmap(e.Data)) e.Handled = true;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Data.Locked) return;
            if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            // Text paste belongs to the TextBox; only intercept image/file paste.
            try
            {
                if (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList())
                {
                    AddFromDataObject(Clipboard.GetDataObject(), null);
                    e.Handled = true;
                }
            }
            catch { /* clipboard busy - let the normal paste path try */ }
        }

        private void AddFromDataObject(IDataObject data, Point? dropPoint)
        {
            if (data == null) return;

            if (data.GetDataPresent(DataFormats.FileDrop) &&
                data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                foreach (var path in paths) AddPath(path, dropPoint);
                return;
            }

            if (data.GetDataPresent(DataFormats.Bitmap))
            {
                if (AddBitmap(data.GetData(DataFormats.Bitmap), dropPoint)) return;
            }

            if (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text))
            {
                var text = (data.GetData(DataFormats.UnicodeText) ?? data.GetData(DataFormats.Text)) as string;
                if (string.IsNullOrEmpty(text)) return;
                var at = TxtBody.CaretIndex;
                TxtBody.Text = TxtBody.Text.Insert(at, text);
                TxtBody.CaretIndex = at + text.Length;
            }
        }

        private void AddPath(string path, Point? dropPoint)
        {
            try
            {
                var isDir = Directory.Exists(path);
                if (!isDir && !File.Exists(path)) return;

                var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
                var isImage = !isDir && ImageExt.Contains(Path.GetExtension(path).ToLowerInvariant());
                string stored = path;
                if (isImage)
                {
                    stored = NoteStore.StoreImage(path);   // keep a private copy
                }
                else if (!isDir)
                {
                    // non-image files are referenced, never copied (they can be huge)
                }

                AddItem(isImage
                    ? NewImageItem(stored, name, dropPoint)
                    : new NoteItem { Kind = "file", Path = stored, Name = name }, dropPoint);
            }
            catch
            {
                // A failed copy still leaves a usable link to the original file.
                try { AddItem(new NoteItem { Kind = "file", Path = path, Name = Path.GetFileName(path) }, null); }
                catch { }
            }
        }

        private bool AddBitmap(object value, Point? dropPoint)
        {
            byte[] png = null;
            try
            {
                if (value is BitmapSource source)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    using (var ms = new MemoryStream()) { encoder.Save(ms); png = ms.ToArray(); }
                }
                else if (value is System.Drawing.Bitmap drawing)
                {
                    using (var ms = new MemoryStream())
                    {
                        drawing.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        png = ms.ToArray();
                    }
                }
            }
            catch { }

            if (png == null || png.Length == 0) return false;
            var name = NoteStore.StorePng(png);
            AddItem(NewImageItem(name, "粘贴图片.png", dropPoint), dropPoint);
            return true;
        }

        private static NoteItem NewImageItem(string stored, string name, Point? dropPoint) =>
            new NoteItem
            {
                Kind = "image",
                Path = stored,
                Name = name,
                X = dropPoint.HasValue ? Math.Max(0, dropPoint.Value.X - 60) : 8,
                Y = dropPoint.HasValue ? Math.Max(0, dropPoint.Value.Y - 45) : 8,
                W = 0, H = 0   // sized from the decoded bitmap once it arrives
            };

        private void AddItem(NoteItem item, Point? dropPoint)
        {
            AddEntry(new NoteEntry(item, FullPathOf(item)), dropPoint);
        }
    }
}
