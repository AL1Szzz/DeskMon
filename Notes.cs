using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DeskMon
{
    // -------------------------------------------------------------- persisted data

    /// <summary>One attachment. Path is an asset file name for images, an absolute path for files.
    /// Images additionally carry their free-floating geometry on the note canvas (W==0 means
    /// "not laid out yet" -> size is derived from the decoded bitmap on first render).</summary>
    [DataContract]
    public sealed class NoteItem
    {
        [DataMember] public string Kind;   // "image" | "file"
        [DataMember] public string Path;
        [DataMember] public string Name;
        [DataMember] public double X = 8, Y = 8, W = 0, H = 0;
    }

    /// <summary>One checklist row inside a note (Google Keep style).</summary>
    [DataContract]
    public sealed class NoteTodo : INotifyPropertyChanged
    {
        private string _text = string.Empty;
        [DataMember] public string Text { get { return _text; } set { _text = value; } }

        private bool _done;
        [DataMember] public bool Done
        {
            get { return _done; }
            set { _done = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Done))); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    [DataContract]
    public sealed class NoteData
    {
        [DataMember] public string Id;
        [DataMember] public double Left = 120, Top = 120, Width = 300, Height = 230;
        [DataMember] public bool Visible = true;
        [DataMember] public bool Locked;
        [DataMember] public string Text = string.Empty;
        [DataMember] public List<NoteTodo> Todos = new List<NoteTodo>();
        [DataMember] public List<NoteItem> Items = new List<NoteItem>();
    }

    [DataContract]
    public sealed class NotesDocument
    {
        [DataMember] public List<NoteData> Notes = new List<NoteData>();
    }

    /// <summary>Runtime view of one attachment; the thumbnail is decoded lazily and never serialized.</summary>
    public sealed class NoteEntry : INotifyPropertyChanged
    {
        public NoteItem Data { get; }
        public string Kind => Data.Kind;
        public string Name => Data.Name;
        public string FullPath { get; }

        private BitmapSource _thumbnail;
        public BitmapSource Thumbnail
        {
            get { return _thumbnail; }
            set { _thumbnail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail))); }
        }

        private readonly Dispatcher _dispatcher;

        public NoteEntry(NoteItem data, string fullPath)
        {
            Data = data;
            FullPath = fullPath;
            _dispatcher = Dispatcher.CurrentDispatcher;   // always created on the UI thread
            if (Kind == "image") LoadThumbnail();
        }

        // Decode off the UI thread and cap the pixel width: a 4K photo must not stall
        // the window or eat tens of MB just to show a small preview.
        private void LoadThumbnail()
        {
            var path = FullPath;
            Task.Run(() =>
            {
                try
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 900;   // images are shown / enlarged freely on the canvas
                    image.UriSource = new Uri(path, UriKind.Absolute);
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
                catch { return null; }
            }).ContinueWith(t =>
            {
                if (t.Result != null) _dispatcher.BeginInvoke(new Action(() => Thumbnail = t.Result));
            });
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    // -------------------------------------------------------------- storage

    internal static class NoteStore
    {
        private static string Base => AppDomain.CurrentDomain.BaseDirectory;
        public static string JsonPath => Path.Combine(Base, "DeskMon.notes.json");
        public static string AssetDir => Path.Combine(Base, "DeskMon.notes");
        public static string AssetPath(string name) => Path.Combine(AssetDir, name);

        public static NotesDocument Load()
        {
            foreach (var path in new[] { JsonPath, JsonPath + ".bak" })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var bytes = File.ReadAllBytes(path);
                    var skip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                    using (var fs = new MemoryStream(bytes, skip, bytes.Length - skip, false))
                    {
                        var doc = (NotesDocument)new DataContractJsonSerializer(typeof(NotesDocument)).ReadObject(fs);
                        if (doc?.Notes == null) continue;
                        foreach (var n in doc.Notes)
                        {
                            if (n.Items == null) n.Items = new List<NoteItem>();
                            if (n.Todos == null) n.Todos = new List<NoteTodo>();
                            if (n.Text == null) n.Text = string.Empty;
                            if (string.IsNullOrEmpty(n.Id)) n.Id = Guid.NewGuid().ToString("N");
                            // Belt and braces: an older bug could duplicate items across
                            // launches; a note never needs two attachments with the same source.
                            n.Items = n.Items.GroupBy(i => i.Kind + "|" + i.Path).Select(g => g.First()).ToList();
                        }
                        return doc;
                    }
                }
                catch { /* fall through to the backup, then to a fresh document */ }
            }
            return new NotesDocument();
        }

        public static void Save(NotesDocument doc)
        {
            var path = JsonPath;
            var temp = path + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(NotesDocument)).WriteObject(fs, doc);
                    fs.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
                else File.Move(temp, path);
            }
            catch { }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        /// <summary>Copy a dropped image into the asset folder; returns its file name.</summary>
        public static string StoreImage(string source)
        {
            Directory.CreateDirectory(AssetDir);
            var name = Guid.NewGuid().ToString("N") + (Path.GetExtension(source) ?? ".png");
            File.Copy(source, AssetPath(name), true);
            return name;
        }

        /// <summary>Encode a clipboard/drop bitmap as a PNG asset; returns its file name.</summary>
        public static string StorePng(byte[] png)
        {
            Directory.CreateDirectory(AssetDir);
            var name = Guid.NewGuid().ToString("N") + ".png";
            File.WriteAllBytes(AssetPath(name), png);
            return name;
        }

        public static void ClearAssets()
        {
            try { if (Directory.Exists(AssetDir)) Directory.Delete(AssetDir, true); } catch { }
        }
    }

    // -------------------------------------------------------------- controller

    /// <summary>
    /// Owns every sticky note window and the notes document. Layer (pinned vs floating)
    /// follows the global Settings.Pinned so notes behave exactly like the monitor bar.
    /// </summary>
    public sealed class NotesController : IDisposable
    {
        private readonly Settings _settings;
        private readonly NotesDocument _doc;
        private readonly List<StickyNoteWindow> _windows = new List<StickyNoteWindow>();
        private readonly DispatcherTimer _saveTimer = new DispatcherTimer();
        private bool _disposed;

        public NotesController(Settings settings)
        {
            _settings = settings;
            _doc = NoteStore.Load();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); Persist(); };
        }

        public int Count => _windows.Count;
        public bool AllVisible => _windows.TrueForAll(w => w.IsVisible);

        /// <summary>Reopen every saved note; on a first run, leave one welcoming note.</summary>
        public void Restore()
        {
            if (_doc.Notes.Count == 0)
            {
                var seed = new NoteData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Text = "把图片、文件或文字拖进来 ✦\n也可以直接 Ctrl+V 粘贴截图。"
                };
                _doc.Notes.Add(seed);
            }

            foreach (var data in _doc.Notes) Open(data);
            ApplyLayers();
            Persist();
        }

        private void Open(NoteData data)
        {
            var window = new StickyNoteWindow(this, data);
            _windows.Add(window);
            if (data.Visible) window.Show();
        }

        public void Add()
        {
            // Cascade new notes so they never land exactly on top of each other.
            var offset = (_windows.Count % 6) * 26;
            var data = new NoteData
            {
                Id = Guid.NewGuid().ToString("N"),
                Left = 140 + offset,
                Top = 140 + offset
            };
            _doc.Notes.Add(data);
            var window = new StickyNoteWindow(this, data);
            _windows.Add(window);
            ApplyLayers(window);
            window.Show();
            window.Activate();
            ScheduleSave();
        }

        /// <summary>× on a note hides it; "show all" from the tray brings everything back.</summary>
        public void Hide(StickyNoteWindow window)
        {
            window.Data.Visible = false;
            window.Hide();
            ScheduleSave();
        }

        public void ShowAll()
        {
            foreach (var w in _windows)
            {
                w.Data.Visible = true;
                w.Show();
                w.Activate();
            }
            ApplyLayers();
            ScheduleSave();
        }

        public void HideAll()
        {
            foreach (var w in _windows) Hide(w);
        }

        public void Remove(StickyNoteWindow window)
        {
            _windows.Remove(window);
            _doc.Notes.Remove(window.Data);
            window.Close();
            ScheduleSave();
        }

        public void Clear()
        {
            foreach (var w in _windows.ToArray()) { w.Close(); }
            _windows.Clear();
            _doc.Notes.Clear();
            NoteStore.ClearAssets();
            Persist();
        }

        /// <summary>Keep notes in the same desktop tier as the monitor bar, re-asserted by the tray timer.</summary>
        public void ApplyLayers()
        {
            foreach (var w in _windows) ApplyLayers(w);
        }

        private void ApplyLayers(StickyNoteWindow window)
        {
            // Pinned: never topmost, never activated -> sits above the wallpaper and below apps.
            // Floating: topmost, so a note can be edited like a real sticky on top of everything.
            window.ShowActivated = _settings.Pinned ? false : true;
            window.Topmost = !_settings.Pinned;
        }

        public void ScheduleSave()
        {
            if (_disposed) return;
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        public void Persist()
        {
            _saveTimer.Stop();
            try { NoteStore.Save(_doc); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Persist();
            foreach (var w in _windows.ToArray()) { try { w.Close(); } catch { } }
            _windows.Clear();
        }
    }
}
