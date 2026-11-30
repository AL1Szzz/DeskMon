using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskMon
{
    /// <summary>A single sticky note: plain text plus a grid of dropped images/files.</summary>
    public partial class StickyNoteWindow : Window
    {
        private static readonly string[] ImageExt =
            { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico" };

        private readonly NotesController _owner;
        private readonly ObservableCollection<NoteEntry> _entries = new ObservableCollection<NoteEntry>();
        private bool _loading = true;

        public NoteData Data { get; }

        public StickyNoteWindow(NotesController owner, NoteData data)
        {
            InitializeComponent();
            _owner = owner;
            Data = data;

            TxtBody.Text = data.Text ?? string.Empty;
            Attachments.ItemsSource = _entries;
            foreach (var item in data.Items) _entries.Add(new NoteEntry(item, FullPathOf(item)));
            UpdateAttachVisibility();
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
            if (e.ChangedButton != MouseButton.Left) return;
            // Let the +/× buttons receive their click instead of starting a drag.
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

        // ---------------------------------------------------------- attachments

        private void UpdateAttachVisibility() =>
            AttachScroll.Visibility = _entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ChipRemove_Click(object sender, RoutedEventArgs e)
        {
            var entry = (sender as FrameworkElement)?.DataContext as NoteEntry;
            if (entry == null) return;
            _entries.Remove(entry);
            Data.Items.Remove(entry.Data);
            UpdateAttachVisibility();
            _owner.ScheduleSave();
        }

        private void Chip_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2) return;
            var entry = (sender as FrameworkElement)?.DataContext as NoteEntry;
            if (entry == null) return;
            try
            {
                if (File.Exists(entry.FullPath) || Directory.Exists(entry.FullPath))
                    Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });
            }
            catch { /* a stale path should never take the note down */ }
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
            AddFromDataObject(e.Data);
            if (HasFilesOrBitmap(e.Data)) e.Handled = true;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            // Text paste belongs to the TextBox; only intercept image/file paste.
            try
            {
                if (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList())
                {
                    AddFromDataObject(Clipboard.GetDataObject());
                    e.Handled = true;
                }
            }
            catch { /* clipboard busy - let the normal paste path try */ }
        }

        private void AddFromDataObject(IDataObject data)
        {
            if (data == null) return;

            if (data.GetDataPresent(DataFormats.FileDrop) &&
                data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                foreach (var path in paths) AddPath(path);
                return;
            }

            if (data.GetDataPresent(DataFormats.Bitmap))
            {
                if (AddBitmap(data.GetData(DataFormats.Bitmap))) return;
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

        private void AddPath(string path)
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

                AddItem(new NoteItem { Kind = isImage ? "image" : "file", Path = stored, Name = name });
            }
            catch
            {
                // A failed copy still leaves a usable link to the original file.
                try { AddItem(new NoteItem { Kind = "file", Path = path, Name = Path.GetFileName(path) }); }
                catch { }
            }
        }

        private bool AddBitmap(object value)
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
            AddItem(new NoteItem { Kind = "image", Path = name, Name = "粘贴图片.png" });
            return true;
        }

        private void AddItem(NoteItem item)
        {
            Data.Items.Add(item);
            _entries.Add(new NoteEntry(item, FullPathOf(item)));
            UpdateAttachVisibility();
            _owner.ScheduleSave();
        }
    }
}
