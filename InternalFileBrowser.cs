using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using System.IO;
using Path = System.IO.Path;

namespace PkgManager.Android;

internal enum InternalFileBrowserMode
{
    PkgFile,
    Folder
}

/// <summary>
/// Searchable in-app filesystem picker for PKG files and folders. It uses the same
/// navigation and row layout for both modes, with an always-visible folder action.
/// </summary>
internal static class InternalFileBrowser
{
    private sealed record Entry(string Name, string FullPath, bool IsDirectory, long Size, DateTime ModifiedAt, int ChildCount);

    private sealed class EntryAdapter : ArrayAdapter<Entry>
    {
        private readonly Activity _activity;

        public EntryAdapter(Activity activity)
            : base(activity, global::Android.Resource.Layout.SimpleListItem1, new List<Entry>())
        {
            _activity = activity;
        }

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var entry = GetItem(position)!;
            var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(_activity, 12), Dp(_activity, 9), Dp(_activity, 12), Dp(_activity, 9));

            var background = new global::Android.Graphics.Drawables.GradientDrawable();
            background.SetColor(Color.ParseColor("#1B2533"));
            background.SetCornerRadius(Dp(_activity, 12));
            background.SetStroke(Dp(_activity, 1), Color.ParseColor("#2C3A4F"));
            row.Background = background;

            var icon = new TextView(_activity)
            {
                Text = entry.IsDirectory ? "📁" : "📦",
                TextSize = 22,
                Gravity = GravityFlags.Center
            };
            row.AddView(icon, new LinearLayout.LayoutParams(Dp(_activity, 42), Dp(_activity, 48)));

            var column = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            column.SetPadding(Dp(_activity, 8), 0, Dp(_activity, 5), 0);
            var title = new TextView(_activity)
            {
                Text = entry.IsDirectory ? entry.Name + "/" : entry.Name,
                TextSize = 14,
                Gravity = GravityFlags.CenterVertical,
                Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle
            };
            title.SetMaxLines(1);
            title.SetTypeface(null, TypefaceStyle.Bold);
            title.SetTextColor(Color.ParseColor("#F0F4FA"));
            var detailText = entry.IsDirectory
                ? (entry.ChildCount < 0 ? "Folder · contents unavailable" : $"Folder · {entry.ChildCount:N0}{(entry.ChildCount >= 500 ? "+" : "")} item(s)")
                : $"PS4 PKG · {FormatSize(entry.Size)}";
            var detail = new TextView(_activity)
            {
                Text = $"{detailText} · {entry.ModifiedAt:yyyy-MM-dd HH:mm}",
                TextSize = 11,
                Ellipsize = global::Android.Text.TextUtils.TruncateAt.End
            };
            detail.SetMaxLines(1);
            detail.SetTextColor(Color.ParseColor("#91A0B4"));
            column.AddView(title);
            column.AddView(detail);
            row.AddView(column, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));

            var trailing = new TextView(_activity)
            {
                Text = entry.IsDirectory ? "OPEN  ›" : "SELECT  ›",
                TextSize = 10,
                Gravity = GravityFlags.Center
            };
            trailing.SetTypeface(null, TypefaceStyle.Bold);
            trailing.SetTextColor(Color.ParseColor("#72D6B2"));
            row.AddView(trailing);
            return row;
        }
    }

    public static void Show(Activity activity, string title, InternalFileBrowserMode mode,
        string initialDirectory, Action<string> onSelected)
    {
        var internalRoot = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath ?? "/storage/emulated/0";
        var currentPath = Directory.Exists(initialDirectory) ? Path.GetFullPath(initialDirectory) : internalRoot;
        var prefs = activity.GetSharedPreferences("pkg_manager_state", global::Android.Content.FileCreationMode.Private);

        var root = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(activity, 14), Dp(activity, 8), Dp(activity, 14), Dp(activity, 8));
        root.SetBackgroundColor(Color.ParseColor("#111823"));

        var navigationRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        navigationRow.SetGravity(GravityFlags.CenterVertical);
        var parentButton = new Button(activity) { Text = "↑", TextSize = 19 };
        parentButton.SetAllCaps(false);
        parentButton.SetTextColor(Color.ParseColor("#E6EAF2"));
        parentButton.SetBackgroundColor(Color.ParseColor("#263140"));
        navigationRow.AddView(parentButton, new LinearLayout.LayoutParams(Dp(activity, 48), Dp(activity, 48))
        {
            RightMargin = Dp(activity, 8)
        });

        var pathBar = new LinearLayout(activity) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
        pathBar.SetGravity(GravityFlags.CenterVertical);
        pathBar.SetPadding(Dp(activity, 10), 0, Dp(activity, 10), 0);
        pathBar.SetBackgroundColor(Color.ParseColor("#263140"));
        var pathLabel = new TextView(activity)
        {
            TextSize = 13,
            Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle,
            Gravity = GravityFlags.CenterVertical
        };
        pathLabel.SetSingleLine(true);
        pathLabel.SetTextColor(Color.ParseColor("#E6EAF2"));
        pathBar.AddView(pathLabel, new LinearLayout.LayoutParams(0, Dp(activity, 48), 1));
        var pathArrow = new TextView(activity) { Text = "▾", TextSize = 22, Gravity = GravityFlags.Center };
        pathArrow.SetTextColor(Color.ParseColor("#72D6B2"));
        pathBar.AddView(pathArrow, new LinearLayout.LayoutParams(Dp(activity, 34), Dp(activity, 48)));
        navigationRow.AddView(pathBar, new LinearLayout.LayoutParams(0, Dp(activity, 48), 1));
        root.AddView(navigationRow);

        var search = new EditText(activity)
        {
            Hint = mode == InternalFileBrowserMode.PkgFile ? "Search folders and .pkg files" : "Search folders",
            TextSize = 14
        };
        search.SetSingleLine(true);
        search.SetTextColor(Color.ParseColor("#F2F5FA"));
        search.SetHintTextColor(Color.ParseColor("#7F8DA2"));
        search.SetPadding(Dp(activity, 13), Dp(activity, 9), Dp(activity, 13), Dp(activity, 9));
        var searchBackground = new global::Android.Graphics.Drawables.GradientDrawable();
        searchBackground.SetColor(Color.ParseColor("#0E141E"));
        searchBackground.SetCornerRadius(Dp(activity, 11));
        searchBackground.SetStroke(Dp(activity, 1), Color.ParseColor("#34465B"));
        search.Background = searchBackground;
        var searchParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(activity, 9), BottomMargin = Dp(activity, 5)
        };
        root.AddView(search, searchParams);

        var status = new TextView(activity) { TextSize = 12 };
        status.SetTextColor(Color.ParseColor("#AAB4C3"));
        status.SetPadding(Dp(activity, 4), Dp(activity, 5), Dp(activity, 4), Dp(activity, 7));
        root.AddView(status, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var list = new ListView(activity) { DividerHeight = Dp(activity, 7) };
        list.SetPadding(0, Dp(activity, 3), 0, Dp(activity, 3));
        list.SetBackgroundColor(Color.ParseColor("#111823"));
        list.SetClipToPadding(false);
        var adapter = new EntryAdapter(activity);
        list.Adapter = adapter;
        root.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));

        var footer = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        footer.SetGravity(GravityFlags.CenterVertical);
        footer.SetPadding(0, Dp(activity, 8), 0, 0);

        var cancelButton = new Button(activity) { Text = "Cancel" };
        cancelButton.SetAllCaps(false);
        cancelButton.SetTextColor(Color.ParseColor("#D6DBE5"));
        cancelButton.SetBackgroundColor(Color.ParseColor("#263140"));

        var selectButton = new Button(activity)
        {
            Text = "Select this folder",
            Enabled = mode == InternalFileBrowserMode.Folder
        };
        selectButton.SetAllCaps(false);
        selectButton.SetTextColor(Color.ParseColor("#101318"));
        selectButton.SetTypeface(null, TypefaceStyle.Bold);
        selectButton.SetBackgroundColor(Color.ParseColor("#72D6B2"));

        footer.AddView(cancelButton, new LinearLayout.LayoutParams(0, Dp(activity, 50), 1));
        if (mode == InternalFileBrowserMode.Folder)
            footer.AddView(selectButton, new LinearLayout.LayoutParams(0, Dp(activity, 50), 1)
            {
                LeftMargin = Dp(activity, 8)
            });
        else
            selectButton.Visibility = ViewStates.Gone;
        root.AddView(footer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(activity, 58)));

        var dialog = new AlertDialog.Builder(activity).SetTitle(title).SetView(root).Create();
        var allEntries = new List<Entry>();

        var downloadPath = Path.Combine(internalRoot, "Download");
        var recentPath = prefs?.GetString("internal_browser_recent_folder", null);
        string? sdCardPath = null;
        try
        {
            if (Directory.Exists("/storage"))
                sdCardPath = Directory.EnumerateDirectories("/storage").FirstOrDefault(path =>
                    !path.Equals("/storage/emulated", StringComparison.OrdinalIgnoreCase) &&
                    !path.Equals("/storage/self", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(path));
        }
        catch { }

        void ApplyFilter()
        {
            var query = search.Text?.Trim() ?? string.Empty;
            adapter.Clear();
            var filtered = allEntries.Where(entry => query.Length == 0 ||
                    entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    entry.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var entry in filtered) adapter.Add(entry);
            var folderCount = filtered.Count(entry => entry.IsDirectory);
            var pkgCount = filtered.Count(entry => !entry.IsDirectory);
            status.Text = mode == InternalFileBrowserMode.PkgFile
                ? $"{folderCount:N0} folder(s) · {pkgCount:N0} PKG file(s) · Tap a PKG to select it"
                : $"{folderCount:N0} folder(s) · Select the current folder using the button below";
        }

        void GoTo(string path)
        {
            if (!Directory.Exists(path))
            {
                status.Text = "This location is not accessible.";
                return;
            }
            currentPath = Path.GetFullPath(path);
            search.Text = string.Empty;
            Refresh();
        }

        void ShowShortcuts()
        {
            var popup = new PopupMenu(activity, pathBar);
            popup.Menu.Add(0, 1, 0, "Download");
            popup.Menu.Add(0, 2, 1, "Internal Storage");
            popup.Menu.Add(0, 3, 2, "SD Card");
            popup.Menu.Add(0, 4, 3, "Recent Folder");
            popup.MenuItemClick += (_, args) =>
            {
                switch (args.Item.ItemId)
                {
                    case 1:
                        GoTo(Directory.Exists(downloadPath) ? downloadPath : internalRoot);
                        break;
                    case 2:
                        GoTo(internalRoot);
                        break;
                    case 3:
                        if (!string.IsNullOrWhiteSpace(sdCardPath)) GoTo(sdCardPath);
                        else status.Text = "No accessible SD card found.";
                        break;
                    case 4:
                        if (!string.IsNullOrWhiteSpace(recentPath) && Directory.Exists(recentPath)) GoTo(recentPath);
                        else status.Text = "No recent folder saved yet.";
                        break;
                }
            };
            popup.Show();
        }

        void Refresh()
        {
            allEntries.Clear();
            pathLabel.Text = currentPath;
            parentButton.Enabled = !string.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(internalRoot), StringComparison.Ordinal);
            selectButton.Enabled = mode == InternalFileBrowserMode.Folder && Directory.Exists(currentPath);
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(currentPath).OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var attributes = File.GetAttributes(dir);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        int count;
                        try { count = Directory.EnumerateFileSystemEntries(dir).Take(500).Count(); }
                        catch { count = -1; }
                        allEntries.Add(new Entry(Path.GetFileName(dir), dir, true, 0, Directory.GetLastWriteTime(dir), count));
                    }
                    catch { }
                }

                if (mode == InternalFileBrowserMode.PkgFile)
                {
                    foreach (var file in Directory.EnumerateFiles(currentPath).OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            if ((info.Attributes & FileAttributes.ReparsePoint) == 0 && info.Name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                                allEntries.Add(new Entry(info.Name, file, false, info.Length, info.LastWriteTime, 0));
                        }
                        catch { }
                    }
                }
                search.Enabled = true;
                ApplyFilter();
                if (allEntries.Count == 0)
                    status.Text = mode == InternalFileBrowserMode.PkgFile
                        ? "No folders or .pkg files here. Use the path bar to jump to Download or another location."
                        : "No subfolders here. You can select the current folder below.";
            }
            catch (Exception ex)
            {
                status.Text = $"Cannot read this folder: {ex.Message}";
                adapter.Clear();
            }
        }

        pathBar.Click += (_, _) => ShowShortcuts();
        parentButton.Click += (_, _) =>
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(currentPath));
            if (!string.IsNullOrWhiteSpace(parent)) GoTo(parent);
        };
        search.TextChanged += (_, _) => ApplyFilter();

        list.ItemClick += (_, args) =>
        {
            if (args.Position < 0 || args.Position >= adapter.Count) return;
            var entry = adapter.GetItem(args.Position);
            if (entry is null) return;
            if (entry.IsDirectory)
            {
                GoTo(entry.FullPath);
                return;
            }
            if (mode == InternalFileBrowserMode.PkgFile)
            {
                prefs?.Edit()?.PutString("internal_browser_recent_folder", currentPath)?.Apply();
                dialog.Dismiss();
                onSelected(entry.FullPath);
            }
        };

        cancelButton.Click += (_, _) => dialog.Cancel();
        selectButton.Click += (_, _) =>
        {
            if (mode != InternalFileBrowserMode.Folder || !Directory.Exists(currentPath)) return;
            prefs?.Edit()?.PutString("internal_browser_recent_folder", currentPath)?.Apply();
            dialog.Dismiss();
            onSelected(currentPath);
        };

        dialog.Show();
        Refresh();
        var metrics = activity.Resources!.DisplayMetrics!;
        var dialogWidth = (int)(metrics.WidthPixels * 0.94);
        var dialogHeight = (int)(metrics.HeightPixels * 0.82);
        dialog.Window?.SetLayout(dialogWidth, dialogHeight);
    }

    private static int Dp(Activity activity, double value) =>
        (int)Math.Round(value * activity.Resources!.DisplayMetrics!.Density);

    private static string FormatSize(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = size;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{size:N0} B" : $"{value:0.##} {units[unit]}";
    }
}
