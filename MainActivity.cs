using Android.App;
using Android.Content;
using Android.Database;
using Android.Net;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using Android.Graphics;
using Android.Runtime;
using System.Globalization;
using OrbisExtract.Core;
using OrbisExtract.Infrastructure.OpenOrbis;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using Uri = Android.Net.Uri;
using Path = System.IO.Path;
using OperationCanceledException = System.OperationCanceledException;

[assembly: UsesPermission("android.permission.INTERNET")]
[assembly: UsesPermission("android.permission.ACCESS_NETWORK_STATE")]
[assembly: UsesPermission("android.permission.ACCESS_WIFI_STATE")]
[assembly: UsesPermission("android.permission.MANAGE_EXTERNAL_STORAGE")]
[assembly: UsesPermission("android.permission.READ_EXTERNAL_STORAGE")]
[assembly: UsesPermission("android.permission.WRITE_EXTERNAL_STORAGE", MaxSdkVersion = 29)]

namespace PkgManager.Android;

[Activity(
    Label = "PS4 PKG Manager",
    MainLauncher = true,
    Exported = true,
    Theme = "@android:style/Theme.Material.NoActionBar")]
public sealed class MainActivity : Activity
{
    private const int PickPkgRequest = 100;
    private const int PickFolderRequest = 101;
    private const int PickRepackSourceRequest = 102;
    private const int PickRepackOutputRequest = 103;
    private const int PickBaseGameRequest = 104;

    private readonly Dictionary<string, LinearLayout> pages = new();
    private static readonly string[] PageOrder =
    {
        "Home", "Open PKG", "Package Info", "Backport", "PKG Browser", "Extract", "Direct Installer",
        "Build Game", "Build Update", "Merge", "Settings"
    };
    private string currentPage = "Home";
    private float edgeGestureStartX;
    private float edgeGestureStartY;
    private bool edgeGestureTracking;
    private Button? menuButton;
    private PopupWindow? navigationPopup;
    private TextView? packageName;
    private TextView? pkgBrowserPackageName;
    private TextView? packageInfo;
    private ImageView? packageArtwork;
    private TextView? packageArtworkCaption;
    private Uri? backportPackageUri;
    private string? backportFolderPath;
    private string backportSourceKind = "pkg";
    private string? lastBackportAuditSourceKey;
    private TextView? backportPackageName;
    private Spinner? backportTargetFirmware;
    private TextView? backportReport;
    private Button? backportAnalyzeButton;
    private Button? backportBuildButton;
    private TextView? backportOutputName;
    private string? backportOutputDirectory;
    private BackportAuditResult? lastBackportAudit;
    private string? backportCompareBasePackagePath;
    private string? backportCompareUpdatePackagePath;
    private TextView? backportCompareBaseName;
    private TextView? backportCompareUpdateName;
    private TextView? backportCompareReport;
    private Button? backportCompareButton;
    private TextView? destinationName;
    private TextView? status;
    private ProgressBar? progress;
    private Button? extractButton;
    private Button? cancelButton;
    private Button? browsePkgFilesButton;
    private Button? singleFileExtractButton;
    private Button? openPkgBrowserButton;
    private TextView? pkgFileSelectionStatus;
    private EditText? pkgFileSearch;
    private TextView? pkgBrowserPath;
    private Button? pkgBrowserUpButton;
    private LinearLayout? pkgFileList;
    private IReadOnlyList<PkgFileEntry> visiblePkgFileEntries = Array.Empty<PkgFileEntry>();
    private sealed record PkgBrowserItem(string Name, string RelativePath, bool IsDirectory, long Size);
    private IReadOnlyList<PkgBrowserItem> visiblePkgBrowserItems = Array.Empty<PkgBrowserItem>();
    private string pkgBrowserCurrentDirectory = "";
    private readonly HashSet<string> selectedPkgFilePaths = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<PkgFileEntry> pkgFileEntries = Array.Empty<PkgFileEntry>();
    private bool pkgFileSelectionLoaded;
    private EditText? directInstallerPs4Ip;
    private TextView? directInstallerPackageName;
    private TextView? directInstallerStatus;
    private ProgressBar? directInstallerProgress;
    private Button? directInstallerChooseButton;
    private Button? directInstallerSendButton;
    private Button? directInstallerStopButton;
    private string? directInstallerSelectedPath;
    private DirectPackageInstallerService? directPackageInstaller;
    private Uri? selectedFolderUri;
    private Uri? selectedPackageUri;
    private string? selectedPackagePath;
    private CancellationTokenSource? extractionCancellation;
    // build marker: update-fix-5 (kept for build.sh), sections-3
    private const int PickMergeUpdateRequest = 105;
    private const int PickMergeDlcRequest = 106;

    // Build Game, Build Update and Merge each keep their own selections and views.
    // The properties below forward to the section whose page is currently shown.
    private sealed class RepackSection
    {
        public string Mode = "game"; // game | update | merge
        public string Prefix = "";
        public Uri? Source;
        public Uri? Output;
        public Uri? Base;
        public Uri? MergeUpdate;
        public List<Uri> Dlc = new();
        public TextView? SourceName;
        public TextView? OutputName;
        public TextView? BaseName;
        public TextView? UpdateName;
        public TextView? DlcName;
        public TextView? Status;
        public Button? BuildButton;
        public Button? Gp4Button;
        public ProgressBar? Progress;
    }

    private readonly List<RepackSection> sections = new();
    private RepackSection active = new();
    private bool repackBusy;

    private Uri? repackSourceUri { get => active.Source; set => active.Source = value; }
    private Uri? repackOutputUri { get => active.Output; set => active.Output = value; }
    private Uri? baseGameUri { get => active.Base; set => active.Base = value; }
    private TextView? baseGameName { get => active.BaseName; set => active.BaseName = value; }
    private TextView? repackSourceName { get => active.SourceName; set => active.SourceName = value; }
    private TextView? repackOutputName { get => active.OutputName; set => active.OutputName = value; }
    private TextView? repackStatus { get => active.Status; set => active.Status = value; }
    private Button? repackBuildButton { get => active.BuildButton; set => active.BuildButton = value; }
    private Button? repackCreateGp4Button { get => active.Gp4Button; set => active.Gp4Button = value; }
    private ProgressBar? repackProgress { get => active.Progress; set => active.Progress = value; }

    private static bool BuildReady(RepackSection s) =>
        s.Source is not null && s.Output is not null && (s.Mode != "merge" || s.MergeUpdate is not null);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.SetStatusBarColor(Color.ParseColor("#0C1119"));
        Window?.SetNavigationBarColor(Color.ParseColor("#0C1119"));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            Window?.SetDecorFitsSystemWindows(true);
        BuildUi();
        RestoreSavedState();
        if (savedInstanceState is null)
            CleanupAbandonedCacheFiles();
        var prefs = GetPrefs();
        var repackState = prefs.GetString("repack_state", "") ?? "";
        var initialPage = RepackForegroundService.IsActive || repackState is "running" or "interrupted"
            ? prefs.GetString("repack_page", "Build Game") ?? "Build Game"
            : "Home";
        ShowPage(pages.ContainsKey(initialPage) ? initialPage : "Home");
        PromptForAllFilesAccess();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (HasAllFilesAccess() && GetPrefs().GetBoolean("all_files_access_prompted", false))
            GetPrefs().Edit()!.PutBoolean("all_files_access_prompted", false).Apply();
    }

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        // Only an inward swipe that starts at the physical left edge opens navigation.
        // Horizontal swipes elsewhere never change pages.
        if (ev is not null)
        {
            var edge = 24f * (Resources?.DisplayMetrics?.Density ?? 1f);
            if (ev.Action == MotionEventActions.Down)
            {
                edgeGestureStartX = ev.GetX();
                edgeGestureStartY = ev.GetY();
                edgeGestureTracking = edgeGestureStartX <= edge;
            }
            else if (ev.Action == MotionEventActions.Up && edgeGestureTracking)
            {
                var dx = ev.GetX() - edgeGestureStartX;
                var dy = Math.Abs(ev.GetY() - edgeGestureStartY);
                edgeGestureTracking = false;
                if (dx >= 80f * (Resources?.DisplayMetrics?.Density ?? 1f) && dx > dy * 1.35f)
                {
                    ShowPage("Home");
                }
            }
            else if (ev.Action == MotionEventActions.Cancel)
            {
                edgeGestureTracking = false;
            }
        }
        return base.DispatchTouchEvent(ev);
    }

    private void ShowNavigationMenu(View anchor)
    {
        navigationPopup?.Dismiss();

        var menu = new LinearLayout(this) { Orientation = Orientation.Vertical };
        menu.SetPadding(10, 10, 10, 10);
        menu.SetBackgroundColor(Color.ParseColor("#1B202A"));

        foreach (var page in PageOrder)
        {
            var item = MakeButton((page == currentPage ? "✓  " : "     ") + page);
            item.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
            item.SetTextColor(Color.ParseColor(page == currentPage ? "#72D6B2" : "#E6EAF2"));
            item.SetPadding(18, 12, 24, 12);
            item.SetBackgroundColor(Color.Transparent);
            item.SetOnClickListener(new ClickAction(() =>
            {
                navigationPopup?.Dismiss();
                ShowPage(page);
            }));
            menu.AddView(item, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        var width = Math.Min((int)(280 * Resources!.DisplayMetrics!.Density),
            (int)(Resources.DisplayMetrics.WidthPixels * 0.82f));
        navigationPopup = new PopupWindow(menu, width, ViewGroup.LayoutParams.WrapContent, true)
        {
            OutsideTouchable = true,
            Elevation = 16
        };
        navigationPopup.SetBackgroundDrawable(new global::Android.Graphics.Drawables.ColorDrawable(
            Color.ParseColor("#1B202A")));
        navigationPopup.ShowAsDropDown(anchor);
    }

    protected override void OnDestroy()
    {
        extractionCancellation?.Cancel();
        extractionCancellation?.Dispose();
        if (selectedPackagePath is not null)
            TryDelete(selectedPackagePath);
        var installer = directPackageInstaller;
        directPackageInstaller = null;
        if (installer is not null)
            _ = installer.DisposeAsync();
        Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        base.OnDestroy();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (resultCode != Result.Ok || data?.Data is null)
            return;

        var uri = data.Data;
        var flags = data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        try { ContentResolver?.TakePersistableUriPermission(uri, flags); }
        catch (Java.Lang.SecurityException) { }

        if (requestCode == PickPkgRequest)
        {
            selectedPackageUri = uri;
            SaveUri("package_uri", uri);
            pkgFileSelectionLoaded = false;
            pkgFileEntries = Array.Empty<PkgFileEntry>();
            selectedPkgFilePaths.Clear();
            pkgBrowserCurrentDirectory = "";
            pkgFileList!.RemoveAllViews();
            pkgFileList.Visibility = ViewStates.Gone;
            var name = GetDisplayName(uri);
            if (!name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
            {
                SetPackageNameText("The selected document does not have a .pkg filename.");
                ShowPage("Open PKG");
                return;
            }
            browsePkgFilesButton!.Enabled = true;
            _ = LoadPackageAsync(uri);
        }
        else if (requestCode == PickFolderRequest)
        {
            selectedFolderUri = uri;
            SaveUri("extract_folder_uri", uri);
            destinationName!.Text = "Selected Android folder";
            status!.Text = "Destination selected. Choose Extract to begin.";
            extractButton!.Enabled = selectedPackageUri is not null;
            browsePkgFilesButton!.Enabled = selectedPackageUri is not null;
        }
        else if (requestCode == PickRepackSourceRequest)
        {
            repackSourceUri = uri;
            SaveUri(active.Prefix + "repack_source_uri", uri);
            repackSourceName!.Text = GetTreeDisplayName(uri);
            repackStatus!.Text = active.Mode == "merge"
                ? "Base game folder selected."
                : "Workspace selected. Create a GP4 project or choose an output folder to build the PKG.";
            repackBuildButton!.Enabled = BuildReady(active);
            repackCreateGp4Button!.Enabled = true;
        }
        else if (requestCode == PickBaseGameRequest)
        {
            baseGameUri = uri;
            SaveUri(active.Prefix + "base_game_uri", uri);
            baseGameName!.Text = "Base game: " + GetDisplayName(uri);
            repackStatus!.Text = "Base game PKG selected. Updates (CATEGORY=gp) are linked to it.";
        }
        else if (requestCode == PickRepackOutputRequest)
        {
            repackOutputUri = uri;
            SaveUri(active.Prefix + "repack_output_uri", uri);
            repackOutputName!.Text = "Selected Android output folder";
            repackStatus!.Text = "Output folder selected. The rebuilt package will be created as a new file; existing files are not overwritten.";
            repackBuildButton!.Enabled = BuildReady(active);
        }
        else if (requestCode == PickMergeUpdateRequest)
        {
            active.MergeUpdate = uri;
            SaveUri(active.Prefix + "merge_update_uri", uri);
            active.UpdateName!.Text = GetTreeDisplayName(uri);
            repackStatus!.Text = "Update folder selected.";
            repackBuildButton!.Enabled = BuildReady(active);
        }
        else if (requestCode == PickMergeDlcRequest)
        {
            if (!active.Dlc.Any(d => d.ToString() == uri.ToString()))
                active.Dlc.Add(uri);
            GetPrefs().Edit()!.PutString(active.Prefix + "merge_dlc_uris", string.Join("\n", active.Dlc.Select(d => d.ToString()))).Apply();
            active.DlcName!.Text = $"{active.Dlc.Count} DLC folder(s) added";
            repackStatus!.Text = "DLC folder added.";
        }
    }

    private void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetFitsSystemWindows(true);
        root.SetBackgroundColor(Color.ParseColor("#0C1119"));

        var appBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        appBar.SetGravity(GravityFlags.CenterVertical);
        appBar.SetPadding(Dp(16), Dp(10), Dp(16), Dp(6));
        backButton = MakeButton("←");
        backButton.TextSize = 20;
        backButton.ContentDescription = "Back to home";
        backButton.Visibility = ViewStates.Gone;
        backButton.SetOnClickListener(new ClickAction(() => ShowPage("Home")));
        appBar.AddView(backButton, new LinearLayout.LayoutParams(Dp(52), ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(12) });
        headerTitle = MakeText("PKG Manager", 22, "#F5F7FB");
        headerTitle.SetTypeface(null, TypefaceStyle.Bold);
        appBar.AddView(headerTitle);
        root.AddView(appBar);

        var scroll = new ScrollView(this);
        var stack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        stack.SetPadding(Dp(14), Dp(14), Dp(14), Dp(24));
        scroll.AddView(stack);

        pages["Home"] = BuildHome(stack);

        packageName = MakeText("No package selected", 17, "#F2F4F8");
        pkgBrowserPackageName = MakeText("No package selected", 15, "#D6DBE5");
        pages["Open PKG"] = AddPage(stack, "Open PKG", "Select a PS4 PKG with the built-in file browser. The original package is only read.",
            packageName, ActionButton("Choose PKG file", OpenPkg),
            ActionButton("Open PKG Browser", () => ShowPage("PKG Browser")));

        packageArtwork = new ImageView(this)
        {
            Visibility = ViewStates.Gone
        };
        packageArtwork.SetScaleType(ImageView.ScaleType.FitCenter);
        packageArtwork.SetMaxHeight((int)(220 * Resources!.DisplayMetrics!.Density));
        packageArtworkCaption = MakeText("No ICON0.PNG image is available in this package.", 12, "#8995A8");
        packageInfo = MakeText("Choose a PKG to read its PARAM.SFO and package header.", 15, "#D6DBE5");
        pages["Package Info"] = AddPage(stack, "Package Information", "Detailed metadata is read from PARAM.SFO and the PKG header. The original PKG is never modified.",
            packageArtwork, packageArtworkCaption, packageInfo,
            ActionButton("Browse PKG contents", () => ShowPage("PKG Browser")),
            ActionButton("Send this PKG to PS4", () => ShowPage("Direct Installer")));

        backportPackageName = MakeText("No PKG or extracted game folder selected.", 14, "#D6DBE5");
        // Only expose targets for which the current Base Game builder has an explicit SDK mapping.
        // 5.05 is blocked by the builder (< 6.00), and 11.00 has no configured mapping.
        var targetFirmwareOptions = new[] { "6.72", "7.02", "8.00", "9.00", "10.00" };
        backportTargetFirmware = new Spinner(this);
        var targetAdapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, global::Android.Resource.Id.Text1, targetFirmwareOptions.ToList());
        targetAdapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        backportTargetFirmware.Adapter = targetAdapter;
        var savedTarget = GetPrefs().GetString("backport_target_firmware", "9.00") ?? "9.00";
        var selectedTargetIndex = Array.IndexOf(targetFirmwareOptions, savedTarget);
        backportTargetFirmware.SetSelection(selectedTargetIndex >= 0 ? selectedTargetIndex : Array.IndexOf(targetFirmwareOptions, "9.00"));
        backportTargetFirmware.ItemSelected += (_, e) =>
        {
            var selectedTarget = targetFirmwareOptions[e.Position];
            GetPrefs().Edit()!.PutString("backport_target_firmware", selectedTarget).Apply();
            // An audit belongs to the exact target firmware used when it ran.
            // Clear stale results immediately when the target changes.
            lastBackportAudit = null;
            lastBackportAuditSourceKey = null;
            if (backportBuildButton is not null) backportBuildButton.Enabled = false;
            if (backportReport is not null)
                backportReport.Text = "Target firmware changed. Run the audit again for this target.";
            if (backportCompareReport is not null)
                backportCompareReport.Text = "Target firmware changed. Run the package comparison again for this target.";
        };
        backportReport = MakeText("Choose a PKG or an extracted game / PS4 dump folder, then run the audit.", 14, "#A9B2C3");
        backportOutputName = MakeText("No output folder selected", 14, "#D6DBE5");
        backportAnalyzeButton = ActionButton("Run deep source audit", () => _ = AnalyzeBackportAsync());
        backportBuildButton = ActionButton("Build Base Game fake PKG", () => _ = BuildBackportAsync());
        backportBuildButton.Enabled = false;
        pages["Backport"] = AddPage(stack, "Backport Studio", "Audit a PKG or extracted PS4 game folder and build a constrained backport. Source files are kept unchanged.",
            MakeText("1) Select source", 17, "#FFFFFF"), backportPackageName,
            ActionButton("Choose PKG for Backport", ChooseBackportPackage),
            ActionButton("Choose extracted game / PS4 dump folder", ChooseBackportFolder),
            ActionButton("Use currently opened PKG", UseCurrentPackageForBackport),
            MakeText("2) Target PS4 firmware", 17, "#FFFFFF"), backportTargetFirmware,
            MakeText("3) Compatibility audit", 17, "#FFFFFF"), backportAnalyzeButton, backportReport,
            MakeText("4) Output folder", 17, "#FFFFFF"), backportOutputName,
            ActionButton("Choose output folder", ChooseBackportOutputFolder),
            MakeText("5) Build", 17, "#FFFFFF"), backportBuildButton,
            MakeText("This release focuses on Base Game (CATEGORY=gd). Plaintext, uncompressed fake-SELF (FSELF) payloads can be unwrapped, patched and rebuilt; retail/encrypted SELF is still blocked. Update backport remains paused until base-game output is proven to boot. Output is a fake PKG for GoldHEN/HEN, not a retail-signed package.", 12, "#8995A8"),
            MakeText("6) Read-only base game / update comparison (Update Builder paused)", 17, "#FFFFFF"),
            backportCompareBaseName = MakeText("Base game PKG: not selected", 13, "#D6DBE5"),
            ActionButton("Choose base-game PKG", ChooseBackportCompareBasePackage),
            backportCompareUpdateName = MakeText("Update PKG: not selected", 13, "#D6DBE5"),
            ActionButton("Choose update PKG", ChooseBackportCompareUpdatePackage),
            backportCompareButton = ActionButton("Compare base game ↔ update", () => _ = CompareBackportPackagesAsync()),
            backportCompareReport = MakeText("Select both packages to compare their metadata and executable file hashes. This is read-only and does not build a package.", 13, "#A9B2C3"));
        backportCompareButton!.Enabled = false;

        pkgFileSelectionStatus = MakeText("Choose a PKG, then read its internal file table.", 13, "#A9B2C3");
        browsePkgFilesButton = ActionButton("Browse content", () => _ = LoadPkgFileListAsync());
        browsePkgFilesButton.Enabled = false;
        pkgFileSearch = new EditText(this)
        {
            Hint = "Search inside this PKG",
            TextSize = 14,
            Enabled = false
        };
        pkgFileSearch.SetSingleLine(true);
        StyleInput(pkgFileSearch);
        pkgBrowserPath = MakeText("PKG root", 12, "#8F9BAD");
        pkgBrowserUpButton = ActionButton("↑ Parent folder", NavigatePkgBrowserUp);
        pkgBrowserUpButton.Enabled = false;
        pkgFileList = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        pkgFileList.SetPadding(0, Dp(4), 0, Dp(8));
        pkgFileSearch.TextChanged += (_, _) => ApplyPkgFileFilter();
        var selectionButtons = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        selectionButtons.AddView(ActionButton("Select all files", SelectAllPkgFiles), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        selectionButtons.AddView(ActionButton("Clear selection", ClearPkgFileSelection), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        singleFileExtractButton = ActionButton("Extract selected files", ExtractSelectedPkgFiles);
        singleFileExtractButton.Enabled = false;
        pages["PKG Browser"] = AddPage(stack, "PKG Browser",
            "Browse content inside the selected PKG. Use each checkbox to select a file or an entire folder. Tap a folder name to enter it; tap a file name to open it with an Android app.",
            pkgBrowserPackageName, ActionButton("Choose / change PKG", OpenPkg), browsePkgFilesButton,
            pkgFileSelectionStatus, pkgFileSearch, pkgBrowserPath, pkgBrowserUpButton, selectionButtons, pkgFileList, singleFileExtractButton);

        destinationName = MakeText("No destination selected", 15, "#D6DBE5");
        status = MakeText("Choose a package and destination folder.", 14, "#A9B2C3");
        progress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Indeterminate = true,
            Visibility = ViewStates.Gone
        };
        var chooseExtractDestination = ActionButton("Choose destination folder", ChooseFolder);
        extractButton = ActionButton("Extract selected PKG files", () => _ = ExtractAsync());
        extractButton.Enabled = false;
        cancelButton = ActionButton("Cancel extraction", () => extractionCancellation?.Cancel());
        cancelButton.Visibility = ViewStates.Gone;
        openPkgBrowserButton = ActionButton("Open PKG Browser", () => ShowPage("PKG Browser"));
        pages["Extract"] = AddPage(stack, "Extract", "Choose where extracted files should be written, then use PKG Browser to choose individual entries or extract everything.",
            destinationName, chooseExtractDestination, openPkgBrowserButton,
            extractButton, progress, status, cancelButton);

        directInstallerPackageName = MakeText("No PKG selected. Choose a file or open one in PKG Manager first.", 14, "#D6DBE5");
        directInstallerPs4Ip = new EditText(this)
        {
            Hint = "PS4 IPv4 address (example: 192.168.1.25)",
            TextSize = 15
        };
        directInstallerPs4Ip.SetSingleLine(true);
        directInstallerPs4Ip.SetTextColor(Color.ParseColor("#F2F4F8"));
        directInstallerPs4Ip.SetHintTextColor(Color.ParseColor("#778396"));
        directInstallerPs4Ip.Text = GetPrefs().GetString("direct_installer_ps4_ip", "") ?? "";
        directInstallerPs4Ip.TextChanged += (_, _) =>
            GetPrefs().Edit()!.PutString("direct_installer_ps4_ip", directInstallerPs4Ip.Text?.Trim() ?? "").Apply();

        directInstallerChooseButton = ActionButton("Choose PKG file", ChooseDirectInstallerPackage);
        directInstallerSendButton = ActionButton("Send PKG using GoldHEN BinLoader", () => _ = StartDirectInstallerAsync());
        directInstallerStopButton = ActionButton("Stop installer server", () => _ = StopDirectInstallerAsync());
        directInstallerStopButton.Enabled = false;

        directInstallerStatus = MakeText(
            "Ready. The phone and PS4 must be on the same LAN. Enable GoldHEN BinLoader on the PS4 before sending.",
            14, "#A9B2C3");
        directInstallerProgress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 1000,
            Progress = 0,
            Indeterminate = true,
            Visibility = ViewStates.Gone
        };

        pages["Direct Installer"] = AddPage(stack, "Direct Package Installer",
            "Sends the selected PKG through the GoldHEN BinLoader payload path. It does not use Remote Package Installer (RPI) or FTP. Keep the app open while the PS4 downloads the package from this phone.",
            MakeText("1) PS4 IPv4 address", 17, "#FFFFFF"), directInstallerPs4Ip,
            MakeText("2) PKG to install", 17, "#FFFFFF"), directInstallerPackageName,
            directInstallerChooseButton,
            MakeText("3) Send using GoldHEN BinLoader", 17, "#FFFFFF"), directInstallerSendButton,
            directInstallerProgress, directInstallerStatus,
            directInstallerStopButton,
            MakeText("Network: port 9898 on this phone is used to serve the PKG. The payload is downloaded once from the upstream DirectPackageInstaller repository and verified before use.", 12, "#8995A8"));

        BuildRepackSections(stack);
        pages["Settings"] = AddPage(stack, "Settings", "Dark theme · ARM64 · Built-in filesystem access",
            MakeText("The app uses its own file browser and direct filesystem paths. It does not create a fixed PS4PKGManager workspace or move your files automatically. Temporary files stay in the app cache and are cleaned after operations.", 14, "#A9B2C3"),
            ActionButton("Manage all files access", OpenAllFilesAccessSettings));

        root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        SetContentView(root);
    }

    private void BuildRepackSections(LinearLayout stack)
    {
        const string note = "The build needs temporary internal storage roughly equal to the output package size. Fake PKGs require GoldHEN or an equivalent HEN.";
        pages["Build Game"] = BuildSection(stack, "game", "Build Game",
            "Builds a base game (CATEGORY=gd) from extracted files or a GP4 project and its source files. The original package is never overwritten. (build: sections-3)", note);
        pages["Build Update"] = BuildSection(stack, "update", "Build Update",
            "Builds a game update (CATEGORY=gp) from extracted update files or a GP4 project. The base game PKG is required and the update only works with that same base game installed.", note);
        pages["Merge"] = BuildSection(stack, "merge", "Merge",
            "Merges an update (and optional DLC) into the base game and builds one base game package. The update's version replaces the base version. DLC files are added to the game image as-is, which only works for games that read DLC from their own folder (experimental).", note);
        active = sections[0];
    }

    private LinearLayout BuildSection(LinearLayout stack, string mode, string title, string description, string note)
    {
        var s = new RepackSection { Mode = mode, Prefix = mode + "_" };
        sections.Add(s);
        s.SourceName = MakeText(mode == "merge" ? "No base game folder selected" : "No extracted folder selected", 15, "#D6DBE5");
        s.OutputName = MakeText("No output folder selected", 15, "#D6DBE5");
        s.BaseName = MakeText("No base game PKG selected", 15, "#D6DBE5");
        s.UpdateName = MakeText("No update folder selected", 15, "#D6DBE5");
        s.DlcName = MakeText("No DLC folders added (optional)", 15, "#D6DBE5");
        s.Status = MakeText(mode == "merge"
            ? "Choose the extracted base game folder, the extracted update folder, optional DLC folders and an output folder."
            : "Choose the extracted files folder and an output folder.", 14, "#A9B2C3");
        s.Progress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Indeterminate = true,
            Visibility = ViewStates.Gone
        };
        s.Gp4Button = ActionButton("Create GP4 project", () => { active = s; _ = CreateGp4Async(); });
        s.Gp4Button.Enabled = false;
        s.BuildButton = ActionButton(mode switch
        {
            "update" => "Build update PKG",
            "merge" => "Build merged game PKG",
            _ => "Build game PKG"
        }, () =>
        {
            active = s;
            _ = mode == "merge" ? MergeAsync() : RepackAsync();
        });
        s.BuildButton.Enabled = false;
        var pickSource = ActionButton(mode == "merge" ? "Choose base game folder" : "Choose extracted folder or GP4 workspace", () => { active = s; ChooseRepackSource(); });
        var pickOutput = ActionButton("Choose output folder", () => { active = s; ChooseRepackOutput(); });
        var pickBase = ActionButton("Choose base game PKG", () => { active = s; ChooseBaseGame(); });
        var pickUpdate = ActionButton("Choose update folder", () => { active = s; ChooseMergeFolder(PickMergeUpdateRequest, "Select the extracted update folder"); });
        var addDlc = ActionButton("Add DLC folder", () => { active = s; ChooseMergeFolder(PickMergeDlcRequest, "Select an extracted DLC folder"); });
        var clearDlc = ActionButton("Clear DLC folders", () =>
        {
            s.Dlc.Clear();
            GetPrefs().Edit()!.PutString(s.Prefix + "merge_dlc_uris", "").Apply();
            s.DlcName!.Text = "No DLC folders added (optional)";
        });
        var background = ActionButton("Allow background processing", OpenBackgroundSettings);
        var noteText = MakeText(note, 14, "#A9B2C3");
        View H(string text) => MakeText(text, 17, "#FFFFFF");

        View[] content = mode switch
        {
            "update" => new View[]
            {
                H("1) Select the extracted update folder or GP4 workspace"), s.SourceName, pickSource, s.Gp4Button,
                H("2) Select the base game PKG"), s.BaseName, pickBase,
                H("3) Select where to save the update PKG"), s.OutputName, pickOutput, background,
                noteText, s.Progress, s.Status, s.BuildButton
            },
            "merge" => new View[]
            {
                H("1) Select the extracted base game folder"), s.SourceName, pickSource,
                H("2) Select the extracted update folder"), s.UpdateName, pickUpdate,
                H("3) Add extracted DLC folders (optional)"), s.DlcName, addDlc, clearDlc,
                H("4) Select where to save the merged game PKG"), s.OutputName, pickOutput, background,
                noteText, s.Progress, s.Status, s.BuildButton
            },
            _ => new View[]
            {
                H("1) Select the extracted game folder or GP4 workspace"), s.SourceName, pickSource, s.Gp4Button,
                H("2) Select where to save the game PKG"), s.OutputName, pickOutput, background,
                noteText, s.Progress, s.Status, s.BuildButton
            }
        };
        return AddPage(stack, title, description, content);
    }

    private LinearLayout AddPage(LinearLayout parent, string title, string description, params View[] content)
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        page.SetPadding(Dp(4), Dp(4), Dp(4), Dp(8));
        var pageTitle = MakeText(title, 25, "#F2F4F8");
        pageTitle.SetTypeface(null, TypefaceStyle.Bold);
        pageTitle.SetPadding(0, 0, 0, Dp(3));
        page.AddView(pageTitle);
        var intro = MakeText(description, 13, "#A9B6C8");
        intro.SetPadding(0, Dp(4), 0, Dp(15));
        page.AddView(intro);
        foreach (var view in content)
        {
            if (view is not Button && view is not EditText && view is not ImageView)
                view.SetPadding(view.PaddingLeft, view.PaddingTop + Dp(3), view.PaddingRight, view.PaddingBottom + Dp(3));
            var parameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = Dp(7)
            };
            page.AddView(view, parameters);
        }
        var pageParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(14)
        };
        parent.AddView(page, pageParams);
        return page;
    }

    private void SetPackageNameText(string value)
    {
        if (packageName is not null) packageName.Text = value;
        if (pkgBrowserPackageName is not null) pkgBrowserPackageName.Text = value;
    }

    private int Dp(float value) => (int)Math.Round(value * (Resources?.DisplayMetrics?.Density ?? 1f));

    private global::Android.Graphics.Drawables.GradientDrawable MakeRoundedBackground(string fill, string stroke = "#344154", float radius = 14)
    {
        var drawable = new global::Android.Graphics.Drawables.GradientDrawable();
        drawable.SetColor(Color.ParseColor(fill));
        drawable.SetCornerRadius(Dp(radius));
        drawable.SetStroke(Dp(1), Color.ParseColor(stroke));
        return drawable;
    }

    private void StyleInput(EditText input)
    {
        input.SetTextColor(Color.ParseColor("#F2F5FA"));
        input.SetHintTextColor(Color.ParseColor("#7F8DA2"));
        input.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        input.Background = MakeRoundedBackground("#0E141E", "#34465B", 12);
        input.TextSize = 15;
    }

    private TextView MakeText(string value, float size, string color)
    {
        var view = new TextView(this) { Text = value, TextSize = size };
        view.SetTextColor(Color.ParseColor(color));
        view.SetPadding(0, Dp(6), 0, Dp(6));
        view.SetLineSpacing(Dp(2), 1.02f);
        return view;
    }

    private Button MakeButton(string text)
    {
        var button = new Button(this) { Text = text, TextSize = 14 };
        button.SetAllCaps(false);
        button.SetTypeface(null, TypefaceStyle.Bold);
        button.SetTextColor(Color.ParseColor("#EAF1F8"));
        var primary = text.StartsWith("Build ") || text.StartsWith("Send") || text.StartsWith("Analyze");
        button.Background = Ripple(MakeRoundedBackground(primary ? "#3B6EF6" : "#1A2231", primary ? "#3B6EF6" : "#2A364A", 16));
        button.StateListAnimator = null;
        button.SetPadding(Dp(16), Dp(13), Dp(16), Dp(13));
        button.SetMinHeight(Dp(50));
        return button;
    }

    private Button ActionButton(string text, Action action)
    {
        var button = MakeButton(text);
        button.SetOnClickListener(new ClickAction(action));
        return button;
    }

    private void ShowPage(string name)
    {
        currentPage = name;
        navigationPopup?.Dismiss();
        var sectionIndex = name switch { "Build Game" => 0, "Build Update" => 1, "Merge" => 2, _ => -1 };
        if (sectionIndex >= 0 && sectionIndex < sections.Count)
        {
            if (repackBusy && !ReferenceEquals(sections[sectionIndex], active))
            {
                Toast.MakeText(this, "A build is running in another section. Wait for it to finish.", ToastLength.Long)?.Show();
                return;
            }
            active = sections[sectionIndex];
            GetPrefs().Edit()!.PutString("repack_page", name).Apply();
        }
        foreach (var page in pages)
            page.Value.Visibility = page.Key == name ? ViewStates.Visible : ViewStates.Gone;
        GetPrefs().Edit()!.PutString("current_page", name).Apply();
        UpdateHeader(name);
    }

    private Button? backButton;
    private TextView? headerTitle;
    private BackToHome? backCallback;
    private bool backRegistered;

    private void UpdateHeader(string name)
    {
        var home = name == "Home";
        if (backButton is not null) backButton.Visibility = home ? ViewStates.Gone : ViewStates.Visible;
        if (headerTitle is not null) headerTitle.Text = home ? "PKG Manager" : "Home";
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        backCallback ??= new BackToHome(() => ShowPage("Home"));
        if (!home && !backRegistered) { OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, backCallback); backRegistered = true; }
        else if (home && backRegistered) { OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(backCallback); backRegistered = false; }
    }

    public override void OnBackPressed()
    {
        if (currentPage != "Home") ShowPage("Home");
        else base.OnBackPressed();
    }

    private sealed class BackToHome(Action action) : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => action();
    }

    private static global::Android.Graphics.Drawables.RippleDrawable Ripple(global::Android.Graphics.Drawables.Drawable content) =>
        new(global::Android.Content.Res.ColorStateList.ValueOf(Color.ParseColor("#33FFFFFF")), content, null);

    private LinearLayout BuildHome(LinearLayout parent)
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        void Group(string title, params (string Icon, string Name, string Hint, string Color)[] tiles)
        {
            var heading = MakeText(title, 15, "#8E9BB0");
            heading.SetPadding(Dp(6), Dp(14), 0, Dp(4));
            page.AddView(heading);
            LinearLayout? row = null;
            for (var i = 0; i < tiles.Length; i++)
            {
                if (i % 2 == 0) { row = new LinearLayout(this) { Orientation = Orientation.Horizontal }; page.AddView(row); }
                var t = tiles[i];
                var card = new LinearLayout(this) { Orientation = Orientation.Vertical, Clickable = true, Focusable = true };
                card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
                card.SetMinimumHeight(Dp(128));
                card.Background = Ripple(MakeRoundedBackground("#151C29", "#232E41", 22));
                card.AddView(MakeText(t.Icon, 26, t.Color));
                var name = MakeText(t.Name, 16, "#F5F7FB");
                name.SetTypeface(null, TypefaceStyle.Bold);
                name.SetPadding(0, 0, 0, 0);
                card.AddView(name);
                card.AddView(MakeText(t.Hint, 12, "#8E9BB0"));
                card.SetOnClickListener(new ClickAction(() => ShowPage(t.Name)));
                row!.AddView(card, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1) { LeftMargin = Dp(5), RightMargin = Dp(5), TopMargin = Dp(5), BottomMargin = Dp(5) });
            }
            if (tiles.Length % 2 == 1) row!.AddView(new View(this), new LinearLayout.LayoutParams(0, 1, 1) { LeftMargin = Dp(5), RightMargin = Dp(5) });
        }
        Group("Build", ("▣", "Build Game", "Base game PKG", "#5B8CFF"), ("⟳", "Build Update", "Update PKG", "#47D7AC"),
            ("⧉", "Merge", "Game, update, DLC", "#B58CFF"));
        Group("Packages", ("▤", "Open PKG", "Choose a file", "#FFB454"), ("ⓘ", "Package Info", "Version and IDs", "#5BC8FF"),
            ("≡", "PKG Browser", "Files inside", "#FF8FA3"), ("⇩", "Extract", "Unpack to a folder", "#47D7AC"));
        Group("Tools", ("➤", "Direct Installer", "Send to PS4", "#5B8CFF"), ("↺", "Backport", "Firmware check", "#FFB454"),
            ("⚙", "Settings", "File access", "#AAB4C5"));
        parent.AddView(page);
        return page;
    }

    private bool HasAllFilesAccess()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            return global::Android.OS.Environment.IsExternalStorageManager;
        return CheckSelfPermission(global::Android.Manifest.Permission.ReadExternalStorage) == global::Android.Content.PM.Permission.Granted &&
               CheckSelfPermission(global::Android.Manifest.Permission.WriteExternalStorage) == global::Android.Content.PM.Permission.Granted;
    }

    private void PromptForAllFilesAccess(bool force = false)
    {
        if (HasAllFilesAccess()) return;
        if (!force && GetPrefs().GetBoolean("all_files_access_prompted", false)) return;
        GetPrefs().Edit()!.PutBoolean("all_files_access_prompted", true).Apply();
        if (Build.VERSION.SdkInt < BuildVersionCodes.R)
        {
            RequestPermissions(
                [global::Android.Manifest.Permission.ReadExternalStorage, global::Android.Manifest.Permission.WriteExternalStorage],
                212);
            return;
        }
        new AlertDialog.Builder(this)
            .SetTitle("Allow file access")
            .SetMessage("PKG Manager uses a built-in file browser to choose game PKGs, extracted folders and output locations. Android requires All files access for direct filesystem browsing. The app will not create a fixed workspace or move files automatically.")
            .SetPositiveButton("Grant access", (_, _) => OpenAllFilesAccessSettings())
            .SetNegativeButton("Not now", (_, _) => { })
            .Show();
    }

    private void OpenAllFilesAccessSettings()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.R)
        {
            PromptForAllFilesAccess();
            return;
        }
        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                Uri.Parse($"package:{PackageName}"));
            StartActivity(intent);
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, $"Could not open storage permission settings: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private bool RequireAllFilesAccess()
    {
        if (HasAllFilesAccess()) return true;
        PromptForAllFilesAccess(force: true);
        return false;
    }

    private string GetBrowserStartDirectory()
    {
        var saved = GetPrefs().GetString("browser_last_path", null);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            var candidate = Directory.Exists(saved) ? saved : Path.GetDirectoryName(saved);
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate)) return candidate;
        }
        return global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath ?? "/storage/emulated/0";
    }

    private void SaveBrowserDirectory(string path)
    {
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            GetPrefs().Edit()!.PutString("browser_last_path", directory).Apply();
    }

    private void BrowseForPkg(string title, Action<string> onSelected)
    {
        if (!RequireAllFilesAccess()) return;
        InternalFileBrowser.Show(this, title, InternalFileBrowserMode.PkgFile, GetBrowserStartDirectory(), path =>
        {
            SaveBrowserDirectory(path);
            onSelected(path);
        });
    }

    private void BrowseForFolder(string title, Action<string> onSelected)
    {
        if (!RequireAllFilesAccess()) return;
        InternalFileBrowser.Show(this, title, InternalFileBrowserMode.Folder, GetBrowserStartDirectory(), path =>
        {
            SaveBrowserDirectory(path);
            onSelected(path);
        });
    }

    private void ChooseDirectInstallerPackage()
    {
        BrowseForPkg("Select a PKG to install on PS4", path =>
        {
            directInstallerSelectedPath = path;
            directInstallerPackageName!.Text = $"{Path.GetFileName(path)}\n{path}";
            directInstallerStatus!.Text = "PKG selected. Enter the PS4 IPv4 address and make sure GoldHEN BinLoader is enabled.";
        });
    }

    private string? GetDirectInstallerPackagePath()
    {
        if (!string.IsNullOrWhiteSpace(directInstallerSelectedPath) && File.Exists(directInstallerSelectedPath))
            return directInstallerSelectedPath;

        if (selectedPackageUri is not null && IsLocalFileUri(selectedPackageUri) &&
            !string.IsNullOrWhiteSpace(selectedPackageUri.Path) && File.Exists(selectedPackageUri.Path))
            return selectedPackageUri.Path;

        return null;
    }

    private async Task StartDirectInstallerAsync()
    {
        if (directPackageInstaller is not null)
        {
            Toast.MakeText(this, "A Direct Installer session is already running.", ToastLength.Short)?.Show();
            return;
        }

        var pkgPath = GetDirectInstallerPackagePath();
        if (pkgPath is null)
        {
            directInstallerStatus!.Text = "Choose a local .pkg file first.";
            return;
        }

        var ps4Ip = directInstallerPs4Ip?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(ps4Ip))
        {
            directInstallerStatus!.Text = "Enter the PS4 IPv4 address first.";
            directInstallerPs4Ip?.RequestFocus();
            return;
        }

        directInstallerChooseButton!.Enabled = false;
        directInstallerSendButton!.Enabled = false;
        directInstallerStopButton!.Enabled = false;
        directInstallerProgress!.Visibility = ViewStates.Visible;
        directInstallerProgress.Indeterminate = true;
        directInstallerProgress.Progress = 0;
        directInstallerStatus!.Text = "Preparing direct installation…";
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        var service = new DirectPackageInstallerService(CacheDir?.AbsolutePath ?? FilesDir!.AbsolutePath);
        directPackageInstaller = service;

        var reporter = new Progress<DirectInstallerProgress>(update =>
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                directInstallerStatus!.Text = update.Message;
                if (update.TotalBytes > 0)
                {
                    directInstallerProgress!.Indeterminate = false;
                    directInstallerProgress.Max = 1000;
                    directInstallerProgress.Progress = (int)Math.Clamp(
                        (double)update.BytesServed / update.TotalBytes * 1000.0, 0, 1000);
                }
                else
                {
                    directInstallerProgress!.Indeterminate = true;
                }
            });
        });

        try
        {
            await service.StartAsync(pkgPath, ps4Ip, reporter);
            directInstallerStopButton!.Enabled = true;
            directInstallerStatus!.Text += "\nThe local server is active. Do not close the app or switch off Wi-Fi until the PS4 finishes downloading.";
            Toast.MakeText(this, "Install request sent to GoldHEN BinLoader.", ToastLength.Long)?.Show();
        }
        catch (Exception ex)
        {
            directInstallerStatus!.Text = $"Direct Installer failed: {ex.Message}";
            directInstallerProgress!.Visibility = ViewStates.Gone;
            directInstallerChooseButton!.Enabled = true;
            directInstallerSendButton!.Enabled = true;
            directInstallerStopButton!.Enabled = false;
            directPackageInstaller = null;
            Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
            await service.DisposeAsync();
        }
    }

    private async Task StopDirectInstallerAsync()
    {
        var service = directPackageInstaller;
        directPackageInstaller = null;
        if (service is not null)
            await service.DisposeAsync();

        directInstallerChooseButton!.Enabled = true;
        directInstallerSendButton!.Enabled = true;
        directInstallerStopButton!.Enabled = false;
        directInstallerProgress!.Visibility = ViewStates.Gone;
        Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        directInstallerStatus!.Text = "Installer server stopped. The PS4 can no longer download this PKG from the phone.";
    }

    private void SelectPackage(Uri uri)
    {
        selectedPackageUri = uri;
        SaveUri("package_uri", uri);
        if (IsLocalFileUri(uri) && !string.IsNullOrWhiteSpace(uri.Path))
        {
            directInstallerSelectedPath = uri.Path;
            if (directInstallerPackageName is not null)
                directInstallerPackageName.Text = $"{Path.GetFileName(uri.Path)}\n{uri.Path}";
        }
        pkgFileSelectionLoaded = false;
        pkgFileEntries = Array.Empty<PkgFileEntry>();
        visiblePkgFileEntries = Array.Empty<PkgFileEntry>();
        selectedPkgFilePaths.Clear();
        pkgFileList!.RemoveAllViews();
        pkgFileList.Visibility = ViewStates.Gone;
        pkgFileSearch!.Text = string.Empty;
        pkgFileSearch.Enabled = false;
        pkgBrowserCurrentDirectory = "";
        singleFileExtractButton!.Enabled = false;
        var name = GetDisplayName(uri);
        if (!name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
        {
            SetPackageNameText("The selected document does not have a .pkg filename.");
            ShowPage("Open PKG");
            return;
        }
        SetPackageNameText(name);
        browsePkgFilesButton!.Enabled = true;
        extractButton!.Enabled = selectedFolderUri is not null;
        _ = LoadPackageAsync(uri);
    }

    private void SelectExtractionFolder(Uri uri)
    {
        selectedFolderUri = uri;
        SaveUri("extract_folder_uri", uri);
        destinationName!.Text = uri.Scheme == "file" ? uri.Path : "Selected folder";
        status!.Text = "Destination selected. Open PKG Browser to choose files to extract.";
        extractButton!.Enabled = selectedPackageUri is not null;
    }

    private void SelectRepackSource(Uri uri)
    {
        repackSourceUri = uri;
        SaveUri(active.Prefix + "repack_source_uri", uri);
        repackSourceName!.Text = uri.Scheme == "file" ? uri.Path : GetTreeDisplayName(uri);
        repackStatus!.Text = active.Mode == "merge"
            ? "Base game folder selected."
            : "Workspace selected. Create a GP4 project or choose an output folder to build the PKG.";
        repackBuildButton!.Enabled = BuildReady(active);
        repackCreateGp4Button!.Enabled = true;
    }

    private static bool IsLocalFileUri(Uri uri) => string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase);

    private Stream OpenUriInputStream(Uri uri)
    {
        if (IsLocalFileUri(uri))
        {
            var path = uri.Path ?? throw new IOException("The selected file URI has no filesystem path.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true);
        }
        return ContentResolver?.OpenInputStream(uri)
            ?? throw new IOException("Android could not open the selected document.");
    }

    private async Task WriteOutputFileAsync(Uri folderUri, string finalName, string temporaryPrefix, Func<Stream, Task> writeContent)
    {
        if (IsLocalFileUri(folderUri))
        {
            var folder = folderUri.Path ?? throw new IOException("The output folder path is missing.");
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
            var finalPath = Path.Combine(folder, finalName);
            if (File.Exists(finalPath))
                throw new IOException($"{finalName} already exists in the selected folder. Choose another folder or move the existing file first.");
            var temporaryPath = Path.Combine(folder, $".{temporaryPrefix}-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                {
                    await writeContent(destination);
                    await destination.FlushAsync();
                    destination.Flush(true);
                }
                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            finally
            {
                if (File.Exists(temporaryPath)) TryDelete(temporaryPath);
            }
            return;
        }

        var rootId = DocumentsContract.GetTreeDocumentId(folderUri);
        var rootDocument = DocumentsContract.BuildDocumentUriUsingTree(folderUri, rootId)!;
        if (SafChildExists(folderUri, rootDocument, finalName))
            throw new IOException($"{finalName} already exists in the selected folder. Choose another folder or move the existing file first.");
        var temporaryName = $".{temporaryPrefix}-{Guid.NewGuid():N}.tmp";
        var pending = DocumentsContract.CreateDocument(ContentResolver!, rootDocument, "application/octet-stream", temporaryName)
            ?? throw new IOException("The selected storage provider could not create an output file.");
        try
        {
            using (var destination = ContentResolver!.OpenOutputStream(pending, "wt")
                ?? throw new IOException("Android could not open the temporary output document."))
                await writeContent(destination);
            var committed = DocumentsContract.RenameDocument(ContentResolver!, pending, finalName);
            if (committed is null) throw new IOException("The storage provider cannot safely rename the completed output; the temporary file will be removed.");
            pending = null!;
        }
        finally
        {
            if (pending is not null)
                try { DocumentsContract.DeleteDocument(ContentResolver!, pending); } catch { }
        }
    }

    private void OpenPkg()
    {
        BrowseForPkg("Select a PS4 PKG", path => SelectPackage(Uri.FromFile(new Java.IO.File(path))));
    }

    private void ChooseFolder()
    {
        BrowseForFolder("Select extraction destination", path => SelectExtractionFolder(Uri.FromFile(new Java.IO.File(path))));
    }

    private void ChooseRepackSource()
    {
        BrowseForFolder(active.Mode == "merge" ? "Select base game folder" : "Select extracted files or GP4 workspace",
            path => SelectRepackSource(Uri.FromFile(new Java.IO.File(path))));
    }

    private void ChooseMergeFolder(int requestCode, string prompt)
    {
        BrowseForFolder(prompt, path =>
        {
            var uri = Uri.FromFile(new Java.IO.File(path));
            if (requestCode == PickMergeUpdateRequest)
            {
                active.MergeUpdate = uri;
                SaveUri(active.Prefix + "merge_update_uri", uri);
                active.UpdateName!.Text = path;
                repackStatus!.Text = "Update folder selected.";
                repackBuildButton!.Enabled = BuildReady(active);
            }
            else if (requestCode == PickMergeDlcRequest)
            {
                if (!active.Dlc.Any(d => d.ToString() == uri.ToString())) active.Dlc.Add(uri);
                GetPrefs().Edit()!.PutString(active.Prefix + "merge_dlc_uris", string.Join("\n", active.Dlc.Select(d => d.ToString()))).Apply();
                active.DlcName!.Text = $"{active.Dlc.Count} DLC folder(s) added";
                repackStatus!.Text = "DLC folder added.";
            }
        });
    }

    private void ChooseBaseGame()
    {
        BrowseForPkg("Select the base game PKG", path =>
        {
            baseGameUri = Uri.FromFile(new Java.IO.File(path));
            SaveUri(active.Prefix + "base_game_uri", baseGameUri);
            baseGameName!.Text = "Base game: " + path;
            repackStatus!.Text = "Base game PKG selected. Updates (CATEGORY=gp) are linked to it.";
        });
    }

    // What an update needs from its base package: the GENERAL_DIGESTS content and game digests
    // (entry 0x80, slots 0 and 1) and the playgo-chunk.dat entry (0x1001).
    private sealed record BasePackageLink(byte[] ContentDigest, byte[] GameDigest, byte[] PlaygoChunkDat);

    private BasePackageLink ReadBasePackageLink()
    {
        if (baseGameUri is null)
            throw new InvalidOperationException("Updates need the base game PKG. Choose it with \"Choose base game PKG\" first.");
        var buffer = new byte[0x80000];
        var total = 0;
        using (var input = OpenUriInputStream(baseGameUri)
            ?? throw new System.IO.IOException("The base game PKG could not be opened."))
        {
            while (total < buffer.Length)
            {
                var read = input.Read(buffer, total, buffer.Length - total);
                if (read <= 0) break;
                total += read;
            }
        }
        uint U32(int o) => ((uint)buffer[o] << 24) | ((uint)buffer[o + 1] << 16) | ((uint)buffer[o + 2] << 8) | buffer[o + 3];
        if (total < 0x2000 || U32(0) != 0x7F434E54)
            throw new InvalidOperationException("The selected base game file is not a PKG.");
        var count = U32(0x10);
        var table = U32(0x18);
        byte[]? digests = null;
        byte[]? playgo = null;
        for (uint i = 0; i < count; i++)
        {
            var entry = (long)table + i * 32L;
            if (entry + 32 > total) break;
            var o = (int)entry;
            var id = U32(o);
            if (id != 0x80 && id != 0x1001) continue;
            var dataOffset = (long)U32(o + 16);
            var dataSize = (long)U32(o + 20);
            if (dataOffset + dataSize > total) break;
            var data = new byte[dataSize];
            Array.Copy(buffer, (int)dataOffset, data, 0, (int)dataSize);
            if (id == 0x80) digests = data;
            else playgo = data;
        }
        if (digests is null || digests.Length < 0x60 || playgo is null)
            throw new InvalidOperationException("The base game PKG is missing its digests or PlayGo data.");
        var content = digests.AsSpan(0x20, 32).ToArray();
        if (content.All(b => b == 0))
            throw new InvalidOperationException("The base game PKG has no content digest.");
        return new BasePackageLink(content, digests.AsSpan(0x40, 32).ToArray(), playgo);
    }

    private void ChooseRepackOutput()
    {
        BrowseForFolder("Select output folder", path =>
        {
            repackOutputUri = Uri.FromFile(new Java.IO.File(path));
            SaveUri(active.Prefix + "repack_output_uri", repackOutputUri);
            repackOutputName!.Text = path;
            repackStatus!.Text = "Output folder selected. The rebuilt package will be created as a new file; existing files are not overwritten.";
            repackBuildButton!.Enabled = BuildReady(active);
        });
    }

    private void OpenBackgroundSettings()
    {
        try
        {
            var power = GetSystemService(PowerService) as PowerManager;
            if (power?.IsIgnoringBatteryOptimizations(PackageName) == true)
            {
                repackStatus!.Text = "Android battery optimization is already disabled for this app. If Realme UI still stops it, set App battery management to Allow background activity in system settings.";
                StartActivity(new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                    Uri.Parse($"package:{PackageName}")));
                return;
            }

            var intent = new Intent(global::Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                Uri.Parse($"package:{PackageName}"));
            StartActivity(intent);
        }
        catch (Exception ex)
        {
            repackStatus!.Text = $"Could not open Android background settings: {ex.Message}";
        }
    }

    private async Task RepackAsync()
    {
        if (repackSourceUri is null || repackOutputUri is null || repackBuildButton is null) return;
        var sourceUri = repackSourceUri;
        var outputUri = repackOutputUri;
        repackBusy = true;
        repackBuildButton.Enabled = false;
        repackStatus!.Text = "Scanning source files…";
        SaveRepackState("running", repackStatus.Text, 0);
        repackProgress!.Progress = 0;
        repackProgress.Indeterminate = true;
        repackProgress.Visibility = ViewStates.Visible;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 201);
        RepackForegroundService.Start(this, "Scanning source files…");
        string? tempPath = null;
        try
        {
            var files = await Task.Run(() => CollectSafFiles(sourceUri));
            var gp4Projects = files.Where(f => f.RelativePath.EndsWith(".gp4", StringComparison.OrdinalIgnoreCase)).ToList();
            PkgProperties properties;
            string category;
            string contentId;
            FSDir root;
            if (gp4Projects.Count > 1)
                throw new InvalidDataException("The selected folder contains multiple GP4 projects. Choose a folder with only the project you want to rebuild.");
            if (gp4Projects.Count == 1)
            {
                var gp4 = gp4Projects[0];
                Gp4Project project;
                using (var input = OpenUriInputStream(gp4.Uri)
                    ?? throw new IOException($"Could not read {gp4.RelativePath}."))
                    project = Gp4Project.ReadFrom(input);
                var sfoFile = project.files.Items.SingleOrDefault(f => string.Equals(f.TargetPath, "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("The GP4 project does not include sce_sys/param.sfo.");
                var sfoSource = ResolveGp4SourcePath(gp4, sfoFile.OrigPath, files);
                using var sfoInput = OpenUriInputStream(sfoSource.Uri)
                    ?? throw new IOException("Could not read the GP4 PARAM.SFO source file.");
                using var sfoMemory = new MemoryStream();
                await sfoInput.CopyToAsync(sfoMemory);
                sfoMemory.Position = 0;
                var sfo = ParamSfo.FromStream(sfoMemory);
                category = sfo["CATEGORY"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
                contentId = sfo["CONTENT_ID"]?.ToString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(contentId))
                    throw new InvalidDataException("PARAM.SFO does not contain CONTENT_ID.");
                sfo["PUBTOOLINFO"] = null;
                sfo["PUBTOOLVER"] = null;
                using var cleanSfo = new MemoryStream();
                sfo.Write(cleanSfo);
                root = BuildGp4SafFileTree(project, gp4, files, cleanSfo.ToArray(), category == "gp");
                var expectedVolumeType = category switch
                {
                    "gd" => VolumeType.pkg_ps4_app,
                    "gp" => VolumeType.pkg_ps4_app, // official gengp4_patch writes updates as pkg_ps4_app
                    _ => throw new InvalidDataException($"CATEGORY '{category}' is unsupported. Choose a base game (gd) or update (gp).")
                };
                var isUpdate = category == "gp";
                var volumeTypeOk = isUpdate
                    ? project.volume.Type is VolumeType.pkg_ps4_app or VolumeType.pkg_ps4_patch
                    : project.volume.Type == expectedVolumeType;
                if (!volumeTypeOk)
                    throw new InvalidDataException($"The GP4 volume type does not match PARAM.SFO CATEGORY '{category}'.");
                if (!string.Equals(project.volume.Package.ContentId, contentId, StringComparison.Ordinal))
                    throw new InvalidDataException("The GP4 content ID does not match sce_sys/param.sfo.");
                var baseLink = category == "gp" ? ReadBasePackageLink() : null;
                properties = new PkgProperties
                {
                    ContentId = contentId,
                    Passcode = string.IsNullOrWhiteSpace(project.volume.Package.Passcode) ? new string('0', 32) : project.volume.Package.Passcode,
                    VolumeType = category == "gp" ? VolumeType.pkg_ps4_app : project.volume.Type,
                    SkipKeystone = category == "gp",
                    IsUpdate = category == "gp",
                    OriginContentDigest = baseLink?.ContentDigest,
                    OriginGameDigest = baseLink?.GameDigest,
                    OriginPlaygoChunkDat = baseLink?.PlaygoChunkDat,
                    TimeStamp = project.volume.TimeStamp,
                    RootDir = root
                };
            }
            else
            {
                var sfoEntry = files.SingleOrDefault(f => string.Equals(f.RelativePath, "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("The selected folder does not contain sce_sys/param.sfo or a GP4 project.");
                byte[] paramSfo;
                using (var input = OpenUriInputStream(sfoEntry.Uri)
                    ?? throw new IOException("Could not read sce_sys/param.sfo."))
                using (var memory = new MemoryStream())
                {
                    await input.CopyToAsync(memory);
                    memory.Position = 0;
                    var sfo = ParamSfo.FromStream(memory);
                    category = sfo["CATEGORY"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
                    contentId = sfo["CONTENT_ID"]?.ToString()?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(contentId))
                        throw new InvalidDataException("PARAM.SFO does not contain CONTENT_ID.");
                    sfo["PUBTOOLINFO"] = null;
                    sfo["PUBTOOLVER"] = null;
                    using var cleanSfo = new MemoryStream();
                    sfo.Write(cleanSfo);
                    paramSfo = cleanSfo.ToArray();
                }
                var volumeType = category switch
                {
                    "gd" => VolumeType.pkg_ps4_app,
                    "gp" => VolumeType.pkg_ps4_app, // official gengp4_patch writes updates as pkg_ps4_app
                    _ => throw new InvalidDataException($"CATEGORY '{category}' is unsupported. Choose a base game (gd) or update (gp).")
                };
                root = BuildSafFileTree(files, sfoEntry.RelativePath, paramSfo, category == "gp");
                var baseLink = category == "gp" ? ReadBasePackageLink() : null;
                properties = new PkgProperties
                {
                    ContentId = contentId,
                    Passcode = new string('0', 32),
                    VolumeType = volumeType,
                    SkipKeystone = category == "gp",
                    IsUpdate = category == "gp",
                    OriginContentDigest = baseLink?.ContentDigest,
                    OriginGameDigest = baseLink?.GameDigest,
                    OriginPlaygoChunkDat = baseLink?.PlaygoChunkDat,
                    TimeStamp = DateTime.UtcNow,
                    RootDir = root
                };
            }
            if (active.Mode == "game" && category != "gd")
                throw new InvalidDataException("This section builds base games only (CATEGORY=gd). Use Build Update for updates.");
            if (active.Mode == "update" && category != "gp")
                throw new InvalidDataException("This section builds updates only (CATEGORY=gp). Use Build Game for base games.");
            repackStatus!.Text = $"Building {category} package from {files.Count:N0} files…";
            RepackForegroundService.Update(this, repackStatus.Text!);
            tempPath = Path.Combine(CacheDir!.AbsolutePath, $"rebuilt-{Guid.NewGuid():N}.pkg");
            await Task.Run(() =>
            {
                void Report(string message) => RunOnUiThread(() =>
                {
                    repackStatus!.Text = message;
                    SaveRepackState("running", message, GetPercentFromMessage(message));
                    RepackForegroundService.Update(this, message);
                    if (TryGetPercentFromMessage(message, out var percent))
                    {
                        repackProgress!.Indeterminate = false;
                        repackProgress.Progress = Math.Clamp(percent, 0, 100);
                    }
                });
                try
                {
                    _ = new PkgBuilder(properties).Write(tempPath, Report);
                }
                catch (PlatformNotSupportedException)
                {
                    TryDelete(tempPath);
                    Report("Parallel file mapping is unavailable; using slower single-thread encryption…");
                    using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024);
                    _ = new PkgBuilder(properties).Write(output, Report);
                    output.Flush(true);
                }
                using var flush = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                flush.Flush(true);
            });

            repackStatus!.Text = "Copying completed package to the selected folder…";
            repackProgress.Indeterminate = true;
            SaveRepackState("running", repackStatus.Text, 0);
            RepackForegroundService.Update(this, repackStatus.Text);
            var finalName = $"{contentId}.pkg";
            await WriteOutputFileAsync(outputUri, finalName, "rebuilt", async destination =>
            {
                await using var builtPackage = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                await builtPackage.CopyToAsync(destination, 1024 * 1024);
            });
            repackStatus!.Text = $"Rebuild complete: {finalName}. This fake PKG requires GoldHEN or an equivalent HEN. Updates also require their matching base game.";
            repackProgress.Progress = 100;
            SaveRepackState("complete", repackStatus.Text, 100);
        }
        catch (Exception ex)
        {
            repackStatus!.Text = $"Rebuild failed: {ex.Message}";
            SaveRepackState("failed", repackStatus.Text, repackProgress.Progress);
        }
        finally
        {
            if (tempPath is not null) TryDelete(tempPath);
            repackBusy = false;
            if (repackBuildButton is not null) repackBuildButton.Enabled = BuildReady(active);
            repackProgress!.Visibility = ViewStates.Gone;
            RepackForegroundService.Stop(this);
            if (GetPrefs().GetString("repack_state", "") == "running")
                SaveRepackState("failed", repackStatus.Text ?? "Repack stopped.", repackProgress.Progress);
        }
    }

    private async Task<ParamSfo> ReadParamSfoAsync(Uri uri, string label)
    {
        using var input = OpenUriInputStream(uri)
            ?? throw new IOException($"Could not read {label}.");
        using var memory = new MemoryStream();
        await input.CopyToAsync(memory);
        memory.Position = 0;
        return ParamSfo.FromStream(memory);
    }

    private async Task MergeAsync()
    {
        var section = active;
        var baseUri = section.Source;
        var updateUri = section.MergeUpdate;
        var outputUri = section.Output;
        if (baseUri is null || updateUri is null || outputUri is null || section.BuildButton is null) return;
        var dlcUris = section.Dlc.ToList();
        repackBusy = true;
        section.BuildButton.Enabled = false;
        section.Status!.Text = "Scanning the base game, update and DLC folders…";
        SaveRepackState("running", section.Status.Text, 0);
        section.Progress!.Progress = 0;
        section.Progress.Indeterminate = true;
        section.Progress.Visibility = ViewStates.Visible;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 201);
        RepackForegroundService.Start(this, "Scanning the base game, update and DLC folders…");
        string? tempPath = null;
        try
        {
            static string Key(string path) => path.Replace('\\', '/').TrimStart('/');
            static bool IsProject(string path) => path.EndsWith(".gp4", StringComparison.OrdinalIgnoreCase);

            var baseFiles = await Task.Run(() => CollectSafFiles(baseUri));
            var updateFiles = await Task.Run(() => CollectSafFiles(updateUri));
            var dlcSets = new List<List<SafFile>>();
            foreach (var dlcUri in dlcUris)
                dlcSets.Add(await Task.Run(() => CollectSafFiles(dlcUri)));

            var merged = new Dictionary<string, SafFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in baseFiles)
                if (!IsProject(file.RelativePath)) merged[Key(file.RelativePath)] = file;
            var baseSfoFile = merged.TryGetValue("sce_sys/param.sfo", out var foundBaseSfo)
                ? foundBaseSfo
                : throw new InvalidDataException("The base game folder does not contain sce_sys/param.sfo.");
            var updateSfoFile = updateFiles.FirstOrDefault(f => string.Equals(Key(f.RelativePath), "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("The update folder does not contain sce_sys/param.sfo.");

            var baseSfo = await ReadParamSfoAsync(baseSfoFile.Uri, "the base game PARAM.SFO");
            var updateSfo = await ReadParamSfoAsync(updateSfoFile.Uri, "the update PARAM.SFO");
            var baseCategory = baseSfo["CATEGORY"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
            var updateCategory = updateSfo["CATEGORY"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
            if (baseCategory != "gd")
                throw new InvalidDataException($"The base game folder has CATEGORY '{baseCategory}'. Choose an extracted base game (gd).");
            if (updateCategory != "gp")
                throw new InvalidDataException($"The update folder has CATEGORY '{updateCategory}'. Choose an extracted update (gp).");
            var contentId = baseSfo["CONTENT_ID"]?.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(contentId))
                throw new InvalidDataException("The base game PARAM.SFO does not contain CONTENT_ID.");
            var updateContentId = updateSfo["CONTENT_ID"]?.ToString()?.Trim() ?? "";
            if (!string.Equals(contentId, updateContentId, StringComparison.Ordinal))
                throw new InvalidDataException("The update does not belong to this base game (different CONTENT_ID).");

            // Update files replace base files. Files that only exist in a dumped retail update
            // (delta info, patch disc map, PlayGo/license data) are not carried over.
            foreach (var file in updateFiles)
            {
                var key = Key(file.RelativePath);
                if (IsProject(key) || key.Equals("sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase) || IsExcludedFromUpdate(key))
                    continue;
                merged[key] = file;
            }
            // DLC files are added to the image as-is (never touching sce_sys).
            foreach (var set in dlcSets)
                foreach (var file in set)
                {
                    var key = Key(file.RelativePath);
                    if (IsProject(key) || key.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase)) continue;
                    merged[key] = file;
                }

            foreach (var name in new[] { "APP_VER", "VERSION" })
            {
                var value = updateSfo[name]?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(value)) continue;
                var maxLength = (baseSfo[name] as Utf8Value)?.MaxLength ?? 8;
                baseSfo.SetValue(name, SfoEntryType.Utf8, value, maxLength);
            }
            baseSfo["PUBTOOLINFO"] = null;
            baseSfo["PUBTOOLVER"] = null;
            byte[] paramBytes;
            using (var sfoOut = new MemoryStream())
            {
                baseSfo.Write(sfoOut);
                paramBytes = sfoOut.ToArray();
            }

            var root = BuildSafFileTree(merged.Values.ToList(), baseSfoFile.RelativePath, paramBytes, false);
            var properties = new PkgProperties
            {
                ContentId = contentId,
                Passcode = new string('0', 32),
                VolumeType = VolumeType.pkg_ps4_app,
                TimeStamp = DateTime.UtcNow,
                RootDir = root
            };
            section.Status!.Text = $"Building merged game from {merged.Count:N0} files…";
            RepackForegroundService.Update(this, section.Status.Text!);
            tempPath = Path.Combine(CacheDir!.AbsolutePath, $"merged-{Guid.NewGuid():N}.pkg");
            await Task.Run(() =>
            {
                void Report(string message) => RunOnUiThread(() =>
                {
                    section.Status!.Text = message;
                    SaveRepackState("running", message, GetPercentFromMessage(message));
                    RepackForegroundService.Update(this, message);
                    if (TryGetPercentFromMessage(message, out var percent))
                    {
                        section.Progress!.Indeterminate = false;
                        section.Progress.Progress = Math.Clamp(percent, 0, 100);
                    }
                });
                try
                {
                    _ = new PkgBuilder(properties).Write(tempPath, Report);
                }
                catch (PlatformNotSupportedException)
                {
                    TryDelete(tempPath);
                    Report("Parallel file mapping is unavailable; using slower single-thread encryption…");
                    using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024);
                    _ = new PkgBuilder(properties).Write(output, Report);
                    output.Flush(true);
                }
                using var flush = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                flush.Flush(true);
            });

            section.Status!.Text = "Copying completed package to the selected folder…";
            section.Progress.Indeterminate = true;
            SaveRepackState("running", section.Status.Text, 0);
            RepackForegroundService.Update(this, section.Status.Text);
            var finalName = $"{contentId}-merged.pkg";
            await WriteOutputFileAsync(outputUri, finalName, "merged", async destination =>
            {
                await using var builtPackage = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                await builtPackage.CopyToAsync(destination, 1024 * 1024);
            });
            section.Status!.Text = $"Merge complete: {finalName}. Install it like a base game; it already contains the update. This fake PKG requires GoldHEN or an equivalent HEN.";
            section.Progress.Progress = 100;
            SaveRepackState("complete", section.Status.Text, 100);
        }
        catch (Exception ex)
        {
            section.Status!.Text = $"Merge failed: {ex.Message}";
            SaveRepackState("failed", section.Status.Text, section.Progress!.Progress);
        }
        finally
        {
            if (tempPath is not null) TryDelete(tempPath);
            repackBusy = false;
            section.BuildButton.Enabled = BuildReady(section);
            section.Progress!.Visibility = ViewStates.Gone;
            RepackForegroundService.Stop(this);
            if (GetPrefs().GetString("repack_state", "") == "running")
                SaveRepackState("failed", section.Status!.Text ?? "Merge stopped.", section.Progress.Progress);
        }
    }

    private async Task CreateGp4Async()
    {
        if (repackSourceUri is null || repackCreateGp4Button is null) return;
        var sourceUri = repackSourceUri;
        repackBusy = true;
        repackCreateGp4Button.Enabled = false;
        if (repackBuildButton is not null) repackBuildButton.Enabled = false;
        repackStatus!.Text = "Scanning workspace for GP4 source files…";
        repackProgress!.Indeterminate = true;
        repackProgress.Visibility = ViewStates.Visible;
        SaveRepackState("running", repackStatus.Text, 0);
        RepackForegroundService.Start(this, repackStatus.Text);
        try
        {
            var files = await Task.Run(() => CollectSafFiles(sourceUri));
            var payloadFiles = files.Where(f => !f.RelativePath.EndsWith(".gp4", StringComparison.OrdinalIgnoreCase)).ToList();
            var sfoFile = payloadFiles.SingleOrDefault(f => string.Equals(f.RelativePath, "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("The selected folder does not contain sce_sys/param.sfo.");
            string category;
            string contentId;
            using (var input = OpenUriInputStream(sfoFile.Uri)
                ?? throw new IOException("Could not read sce_sys/param.sfo."))
            using (var memory = new MemoryStream())
            {
                await input.CopyToAsync(memory);
                memory.Position = 0;
                var sfo = ParamSfo.FromStream(memory);
                category = sfo["CATEGORY"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
                contentId = sfo["CONTENT_ID"]?.ToString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(contentId))
                    throw new InvalidDataException("PARAM.SFO does not contain CONTENT_ID.");
            }
            var volumeType = category switch
            {
                "gd" => VolumeType.pkg_ps4_app,
                "gp" => VolumeType.pkg_ps4_app, // official gengp4_patch writes updates as pkg_ps4_app
                _ => throw new InvalidDataException($"CATEGORY '{category}' is unsupported. Choose a base game (gd) or update (gp).")
            };
            var project = Gp4Project.Create(volumeType);
            project.volume.Package.ContentId = contentId;
            project.volume.Package.Passcode = new string('0', 32);
            project.volume.TimeStamp = DateTime.UtcNow;
            var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in payloadFiles)
            {
                var targetPath = NormalizeGp4Path(file.RelativePath, "source");
                if (category == "gp" && IsExcludedFromUpdate(targetPath)) continue;
                if (!targetPaths.Add(targetPath))
                    throw new InvalidDataException($"Multiple files map to GP4 path '{targetPath}'. Rename the duplicate files and try again.");
                var parts = targetPath.Split('/');
                Dir? parent = null;
                for (var i = 0; i < parts.Length - 1; i++)
                    parent = project.AddDir(parent, parts[i]);
                project.files.Items.Add(new Gp4File { OrigPath = targetPath, TargetPath = targetPath });
            }

            var projectName = $"{contentId}.gp4";
            using var projectData = new MemoryStream();
            Gp4Project.WriteTo(project, projectData);
            projectData.Position = 0;
            await WriteOutputFileAsync(sourceUri, projectName, "gp4", async destination =>
                await projectData.CopyToAsync(destination));
            repackStatus!.Text = $"Created {projectName} in the selected workspace. Choose an output folder and tap Rebuild fake PKG to build from it.";
            SaveRepackState("complete", repackStatus.Text, 100);
        }
        catch (Exception ex)
        {
            repackStatus!.Text = $"GP4 creation failed: {ex.Message}";
            SaveRepackState("failed", repackStatus.Text, 0);
        }
        finally
        {
            repackProgress!.Visibility = ViewStates.Gone;
            RepackForegroundService.Stop(this);
            repackBusy = false;
            repackCreateGp4Button.Enabled = repackSourceUri is not null;
            if (repackBuildButton is not null)
                repackBuildButton.Enabled = BuildReady(active);
        }
    }

    private List<SafFile> CollectSafFiles(Uri treeUri)
    {
        var result = new List<SafFile>();
        if (IsLocalFileUri(treeUri))
        {
            var rootPath = treeUri.Path ?? throw new IOException("The selected folder path is missing.");
            if (!Directory.Exists(rootPath)) throw new DirectoryNotFoundException(rootPath);
            void VisitLocal(string directory, string prefix)
            {
                foreach (var subdirectory in Directory.EnumerateDirectories(directory).OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase))
                {
                    var attributes = File.GetAttributes(subdirectory);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var name = Path.GetFileName(subdirectory);
                    ValidateBrowserEntryName(name);
                    VisitLocal(subdirectory, prefix.Length == 0 ? name : $"{prefix}/{name}");
                }
                foreach (var filePath in Directory.EnumerateFiles(directory).OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(filePath);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var name = info.Name;
                    ValidateBrowserEntryName(name);
                    if (prefix.Length == 0 && name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)) continue;
                    var relative = prefix.Length == 0 ? name : $"{prefix}/{name}";
                    result.Add(new SafFile(relative, Uri.FromFile(new Java.IO.File(filePath)), info.Length));
                }
            }
            VisitLocal(rootPath, "");
            if (result.Count == 0) throw new InvalidDataException("The selected folder is empty.");
            return result.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
        }

        const string directoryMime = "vnd.android.document/directory";
        var rootId = DocumentsContract.GetTreeDocumentId(treeUri);
        var rootUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, rootId)!;
        void Visit(Uri parent, string prefix)
        {
            var parentId = DocumentsContract.GetDocumentId(parent);
            var children = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentId);
            using var cursor = ContentResolver!.Query(children,
                [DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName,
                 DocumentsContract.Document.ColumnMimeType, DocumentsContract.Document.ColumnSize], null, null, null)
                ?? throw new IOException("The selected storage provider could not list the folder.");
            while (cursor.MoveToNext())
            {
                var name = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDisplayName));
                if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Contains(':'))
                    throw new InvalidDataException($"Invalid file or folder name: {name}");
                var documentId = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDocumentId));
                var childUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, documentId)!;
                var mime = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnMimeType));
                var relative = prefix.Length == 0 ? name : $"{prefix}/{name}";
                if (mime == directoryMime)
                {
                    Visit(childUri, relative);
                }
                else if (!(prefix.Length == 0 && name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)))
                {
                    var sizeIndex = cursor.GetColumnIndex(DocumentsContract.Document.ColumnSize);
                    var size = sizeIndex >= 0 && !cursor.IsNull(sizeIndex) ? cursor.GetLong(sizeIndex) : -1;
                    if (size < 0) throw new IOException($"The provider did not report the size of {relative}.");
                    result.Add(new SafFile(relative, childUri, size));
                }
            }
        }
        Visit(rootUri, "");
        if (result.Count == 0) throw new InvalidDataException("The selected folder is empty.");
        return result.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
    }

    private bool SafChildExists(Uri treeUri, Uri parent, string name)
    {
        if (IsLocalFileUri(treeUri))
        {
            var folder = parent.Path ?? treeUri.Path ?? throw new IOException("The output folder path is missing.");
            return File.Exists(Path.Combine(folder, name)) || Directory.Exists(Path.Combine(folder, name));
        }
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, DocumentsContract.GetDocumentId(parent));
        using var cursor = ContentResolver!.Query(children, [DocumentsContract.Document.ColumnDisplayName], null, null, null)
            ?? throw new IOException("The selected storage provider could not check for an existing output file.");
        while (cursor.MoveToNext())
            if (string.Equals(cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDisplayName)), name, StringComparison.Ordinal))
                return true;
        return false;
    }

    // Files that exist in a dumped retail update but are not part of an update built with
    // Sony's gengp4_patch/orbis-pub-gen. They are either generated by the PKG builder
    // (PlayGo, license, psreserved) or mark the package as a delta patch / base-only data,
    // which makes the console report the update file as corrupted.
    private static bool IsExcludedFromUpdate(string relativePath)
    {
        var p = relativePath.Replace('\\', '/').TrimStart('/');
        if (p.Equals("sce_discmap.plt", StringComparison.OrdinalIgnoreCase) ||
            p.Equals("sce_discmap_patch.plt", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!p.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase)) return false;
        var sub = p.Substring("sce_sys/".Length);
        return sub.Equals("keystone", StringComparison.OrdinalIgnoreCase)
            || sub.Equals("origin-deltainfo.dat", StringComparison.OrdinalIgnoreCase)
            || sub.Equals("psreserved.dat", StringComparison.OrdinalIgnoreCase)
            || sub.Equals("license.dat", StringComparison.OrdinalIgnoreCase)
            || sub.Equals("license.info", StringComparison.OrdinalIgnoreCase)
            || sub.StartsWith("playgo-", StringComparison.OrdinalIgnoreCase)
            || sub.StartsWith("app/", StringComparison.OrdinalIgnoreCase)
            || sub.Equals("about/right.sprx", StringComparison.OrdinalIgnoreCase);
    }

    private FSDir BuildSafFileTree(List<SafFile> files, string paramSfoPath, byte[] paramSfo, bool isUpdate = false)
    {
        var root = new FSDir();
        foreach (var file in files)
        {
            if (isUpdate && IsExcludedFromUpdate(file.RelativePath)) continue;
            var parts = file.RelativePath.Split('/');
            var parent = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var child = parent.Dirs.FirstOrDefault(d => d.name == parts[i]);
                if (child is null)
                {
                    child = new FSDir { name = parts[i], Parent = parent };
                    parent.Dirs.Add(child);
                }
                parent = child;
            }
            var name = parts[^1];
            FSFile payload;
            if (string.Equals(file.RelativePath, paramSfoPath, StringComparison.OrdinalIgnoreCase))
            {
                payload = new FSFile(stream => stream.Write(paramSfo, 0, paramSfo.Length), name, paramSfo.Length);
            }
            else
            {
                payload = new FSFile(stream =>
                {
                    using var input = OpenUriInputStream(file.Uri)
                        ?? throw new IOException($"Could not read {file.RelativePath}.");
                    CopySafFileExactly(input, stream, file);
                }, name, file.Size);
            }
            payload.Parent = parent;
            parent.Files.Add(payload);
        }
        return root;
    }

    private FSDir BuildGp4SafFileTree(Gp4Project project, SafFile gp4File, List<SafFile> availableFiles, byte[] cleanParamSfo, bool isUpdate = false)
    {
        var byPath = new Dictionary<string, SafFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in project.files.Items)
        {
            var targetPath = NormalizeGp4Path(entry.TargetPath, "target");
            var source = ResolveGp4SourcePath(gp4File, entry.OrigPath, availableFiles);
            if (!byPath.TryAdd(targetPath, new SafFile(targetPath, source.Uri, source.Size)))
                throw new InvalidDataException($"The GP4 project lists target path '{targetPath}' more than once.");
        }

        if (!byPath.ContainsKey("sce_sys/param.sfo"))
            throw new InvalidDataException("The GP4 project does not include sce_sys/param.sfo.");
        return BuildSafFileTree(byPath.Values.ToList(), "sce_sys/param.sfo", cleanParamSfo, isUpdate);
    }

    private static SafFile ResolveGp4SourcePath(SafFile gp4File, string? originalPath, List<SafFile> availableFiles)
    {
        var sourcePath = NormalizeGp4Path(originalPath, "source");
        var projectDirectory = Path.GetDirectoryName(gp4File.RelativePath)?.Replace('\\', '/') ?? "";
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(projectDirectory))
            candidates.Add($"{projectDirectory}/{sourcePath}");
        candidates.Add(sourcePath);
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var match = availableFiles.SingleOrDefault(f => string.Equals(f.RelativePath, candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        throw new FileNotFoundException($"The GP4 source file '{originalPath}' was not found in the selected workspace.");
    }

    private static string NormalizeGp4Path(string? path, string kind)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException($"The GP4 {kind} path is empty.");
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            throw new InvalidDataException($"The GP4 {kind} path '{path}' must be relative to the selected workspace.");
        var parts = normalized.Split('/');
        if (parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
            throw new InvalidDataException($"The GP4 {kind} path '{path}' is not a safe relative path.");
        return string.Join('/', parts);
    }

    private static void ValidateBrowserEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Contains(':'))
            throw new InvalidDataException($"Invalid file or folder name: {name}");
    }

    private sealed record SafFile(string RelativePath, Uri Uri, long Size);

    private static void CopySafFileExactly(Stream source, Stream destination, SafFile file)
    {
        var buffer = new byte[128 * 1024];
        long copied = 0;
        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            copied = checked(copied + read);
            if (copied > file.Size)
                throw new IOException($"{file.RelativePath} grew while rebuilding ({copied} bytes; expected {file.Size}).");
            destination.Write(buffer, 0, read);
        }

        if (copied != file.Size)
            throw new IOException($"{file.RelativePath} changed while rebuilding ({copied} bytes; expected {file.Size}).");
    }

    private async Task LoadPackageAsync(Uri uri)
    {
        status!.Text = "Preparing package for random-access inspection…";
        SetPackageNameText("Reading package…");
        string? temporaryPath = null;
        try
        {
            string packagePath;
            if (IsLocalFileUri(uri))
            {
                packagePath = uri.Path ?? throw new IOException("The selected PKG path is missing.");
            }
            else
            {
                temporaryPath = Path.Combine(CacheDir!.AbsolutePath, $"pkg-{Guid.NewGuid():N}.pkg");
                await CopyFromUriAsync(uri, temporaryPath, CancellationToken.None);
                packagePath = temporaryPath;
            }
            var info = await Task.Run(() => ReadPackageDetails(packagePath));
            var name = GetDisplayName(uri);

            var previous = selectedPackagePath;
            selectedPackagePath = null;
            selectedPackageUri = uri;
            SaveUri("package_uri", uri);
            SetPackageNameText(name);
            packageInfo!.Text = FormatPackageDetails(info);
            DisplayPackageArtwork(info.IconData);
            status!.Text = "Package opened. PARAM.SFO and PKG header were read; original file was not modified.";
            extractButton!.Enabled = selectedFolderUri is not null;
            if (previous is not null) TryDelete(previous);
            if (temporaryPath is not null) TryDelete(temporaryPath);
            temporaryPath = null;
            ShowPage("Package Info");
        }
        catch (Exception ex)
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
            SetPackageNameText($"Could not inspect package: {ex.Message}");
            ShowPage("Open PKG");
        }
    }

    private sealed record PackageDetails(
        string Title,
        string TitleId,
        string ContentId,
        string Category,
        string AppVersion,
        string PackageVersion,
        string SdkVersion,
        string MinimumFirmware,
        string MinimumFirmwareRaw,
        string PackageContentType,
        string DrmType,
        string PackageFlags,
        uint EntryCount,
        long PackageSize,
        long PfsImageSize,
        long FileSize,
        IReadOnlyList<string> SfoFields,
        byte[] IconData);

    private static PackageDetails ReadPackageDetails(string packagePath)
    {
        using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pkg = new PkgReader(stream).ReadPkg();
        var sfo = pkg.ParamSfo?.ParamSfo;

        string ReadSfo(string key)
        {
            try
            {
                return sfo?.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        var categoryCode = ReadSfo("CATEGORY").ToLowerInvariant();
        var category = categoryCode switch
        {
            "gd" => "Base game (gd)",
            "gp" => "Game update (gp)",
            "ac" => "DLC / add-on (ac)",
            "al" => "Add-on data (al)",
            "" => "Unknown",
            _ => $"{categoryCode} (unrecognized)"
        };

        var systemValue = sfo?.GetValueByName("SYSTEM_VER");
        var systemVersionRaw = systemValue is IntegerValue systemInteger
            ? $"0x{unchecked((uint)systemInteger.Value):X8}"
            : ReadSfo("SYSTEM_VER");
        var minimumFirmware = BackportAuditService.FormatSystemFirmware(systemVersionRaw);
        var sdkVersion = BackportAuditService.ExtractSdkVersion(ReadSfo("PUBTOOLINFO"));
        var contentType = pkg.Header.content_type switch
        {
            ContentType.GD => "GD — PS4 application package",
            ContentType.AC => "AC — add-on package",
            ContentType.AL => "AL — add-on data package",
            ContentType.DP => "DP — delta package",
            _ => pkg.Header.content_type.ToString()
        };
        var drm = pkg.Header.drm_type switch
        {
            DrmType.PS4 => "PS4",
            DrmType.NONE => "None",
            _ => pkg.Header.drm_type.ToString()
        };

        byte[] iconData = Array.Empty<byte>();
        var icon = pkg.Metas?.Metas?.FirstOrDefault(entry => entry.id == EntryId.ICON0_PNG)
            ?? pkg.Metas?.Metas?.FirstOrDefault(entry => entry.id == EntryId.ICON0_00_PNG);
        if (icon is not null && icon.DataSize > 0 && icon.DataSize <= 4 * 1024 * 1024 &&
            (long)icon.DataOffset + icon.DataSize <= stream.Length)
        {
            var originalPosition = stream.Position;
            try
            {
                iconData = new byte[checked((int)icon.DataSize)];
                stream.Position = (long)icon.DataOffset;
                var readTotal = 0;
                while (readTotal < iconData.Length)
                {
                    var read = stream.Read(iconData, readTotal, iconData.Length - readTotal);
                    if (read <= 0) break;
                    readTotal += read;
                }
                if (readTotal != iconData.Length)
                    iconData = Array.Empty<byte>();
            }
            finally
            {
                stream.Position = originalPosition;
            }
        }

        var contentId = ReadSfo("CONTENT_ID");
        if (string.IsNullOrWhiteSpace(contentId))
            contentId = pkg.Header.content_id ?? string.Empty;
        var sfoFields = sfo?.Values
            .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(value => $"{value.Name}: {(value.ToString() ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim()}")
            .ToArray() ?? Array.Empty<string>();

        return new PackageDetails(
            string.IsNullOrWhiteSpace(ReadSfo("TITLE")) ? Path.GetFileNameWithoutExtension(packagePath) : ReadSfo("TITLE"),
            ReadSfo("TITLE_ID"),
            contentId,
            category,
            ReadSfo("APP_VER"),
            ReadSfo("VERSION"),
            sdkVersion,
            minimumFirmware,
            systemVersionRaw,
            contentType,
            drm,
            pkg.Header.flags.ToString(),
            pkg.Header.entry_count,
            checked((long)pkg.Header.package_size),
            checked((long)pkg.Header.pfs_image_size),
            stream.Length,
            sfoFields,
            iconData);
    }

    private static string FormatPackageDetails(PackageDetails info)
    {
        static string OrUnavailable(string value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
        return $"Application: {info.Title}" +
            $"\nTitle ID: {OrUnavailable(info.TitleId)}" +
            $"\nContent ID: {OrUnavailable(info.ContentId)}" +
            $"\nCategory: {info.Category}" +
            $"\nApplication version (APP_VER): {OrUnavailable(info.AppVersion)}" +
            $"\nPackage version (VERSION): {OrUnavailable(info.PackageVersion)}" +
            $"\nSDK version (PUBTOOLINFO): {OrUnavailable(info.SdkVersion)}" +
            $"\nMinimum firmware (SYSTEM_VER): {info.MinimumFirmware}" +
            (string.IsNullOrWhiteSpace(info.MinimumFirmwareRaw) ? string.Empty : $" ({info.MinimumFirmwareRaw})") +
            $"\nPKG content type: {info.PackageContentType}" +
            $"\nDRM type: {info.DrmType}" +
            $"\nPKG flags: {OrUnavailable(info.PackageFlags)}" +
            $"\nPKG table entries: {info.EntryCount:N0}" +
            $"\nPKG file size: {FormatBytes(info.FileSize)}" +
            $"\nHeader package size: {FormatBytes(info.PackageSize)}" +
            $"\nPFS image size: {FormatBytes(info.PfsImageSize)}" +
            "\n\nPARAM.SFO fields:\n" +
            (info.SfoFields.Count == 0 ? "Unavailable" : string.Join("\n", info.SfoFields));
    }

    private void DisplayPackageArtwork(byte[] iconData)
    {
        if (packageArtwork is null || packageArtworkCaption is null) return;
        if (iconData.Length == 0)
        {
            packageArtwork.SetImageDrawable(null);
            packageArtwork.Visibility = ViewStates.Gone;
            packageArtworkCaption.Text = "No readable ICON0.PNG image was found in this package.";
            return;
        }

        var bitmap = BitmapFactory.DecodeByteArray(iconData, 0, iconData.Length);
        if (bitmap is null)
        {
            packageArtwork.SetImageDrawable(null);
            packageArtwork.Visibility = ViewStates.Gone;
            packageArtworkCaption.Text = "ICON0.PNG exists, but Android could not decode the image.";
            return;
        }

        packageArtwork.SetImageBitmap(bitmap);
        packageArtwork.Visibility = ViewStates.Visible;
        packageArtworkCaption.Text = "Package artwork: sce_sys/ICON0.PNG";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "Unknown";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }

    private void ChooseBackportPackage()
    {
        BrowseForPkg("Select a base-game PKG for backport compatibility analysis", path =>
        {
            backportSourceKind = "pkg";
            backportFolderPath = null;
            backportPackageUri = Uri.FromFile(new Java.IO.File(path));
            GetPrefs().Edit()!
                .PutString("backport_source_kind", "pkg")
                .Remove("backport_folder_path")
                .Apply();
            SaveUri("backport_package_uri", backportPackageUri);
            lastBackportAudit = null;
            lastBackportAuditSourceKey = null;
            backportBuildButton!.Enabled = false;
            backportPackageName!.Text = $"PKG: {Path.GetFileName(path)}\n{path}";
            backportReport!.Text = "PKG selected. Run the deep audit before building.";
        });
    }

    private void ChooseBackportFolder()
    {
        BrowseForFolder("Select an extracted PS4 game folder or PS4 dump", path =>
        {
            backportSourceKind = "folder";
            backportFolderPath = Path.GetFullPath(path);
            backportPackageUri = null;
            GetPrefs().Edit()!
                .PutString("backport_source_kind", "folder")
                .PutString("backport_folder_path", backportFolderPath)
                .Remove("backport_package_uri")
                .Apply();
            lastBackportAudit = null;
            lastBackportAuditSourceKey = null;
            backportBuildButton!.Enabled = false;
            backportPackageName!.Text = $"Extracted folder / PS4 dump:\n{backportFolderPath}";
            backportReport!.Text = "Folder selected. The app will locate sce_sys/param.sfo and inspect executable files below it.";
        });
    }

    private void UseCurrentPackageForBackport()
    {
        if (selectedPackageUri is null)
        {
            backportReport!.Text = "Open a PKG in the main PKG Manager first, or choose one directly in this section.";
            return;
        }
        backportSourceKind = "pkg";
        backportFolderPath = null;
        backportPackageUri = selectedPackageUri;
        GetPrefs().Edit()!
            .PutString("backport_source_kind", "pkg")
            .Remove("backport_folder_path")
            .Apply();
        SaveUri("backport_package_uri", backportPackageUri);
        lastBackportAudit = null;
        lastBackportAuditSourceKey = null;
        backportBuildButton!.Enabled = false;
        backportPackageName!.Text = "PKG: " + GetDisplayName(selectedPackageUri);
        backportReport!.Text = "Using the currently opened PKG. Run the deep audit when ready.";
    }

    private string? GetBackportSourceKey()
    {
        if (backportSourceKind == "folder")
        {
            if (string.IsNullOrWhiteSpace(backportFolderPath)) return null;
            try { return "folder:" + Path.GetFullPath(backportFolderPath); }
            catch { return null; }
        }
        return backportPackageUri is null ? null : "pkg:" + backportPackageUri.ToString();
    }

    private void ChooseBackportCompareBasePackage()
    {
        BrowseForPkg("Select the base-game PKG for comparison", path =>
        {
            backportCompareBasePackagePath = Path.GetFullPath(path);
            GetPrefs().Edit()!.PutString("backport_update_base_pkg_path", backportCompareBasePackagePath).Apply();
            backportCompareBaseName!.Text = $"Base game PKG: {Path.GetFileName(path)}";
            backportCompareReport!.Text = "Base-game PKG selected. Choose the matching update PKG.";
            backportCompareButton!.Enabled = !string.IsNullOrWhiteSpace(backportCompareUpdatePackagePath) &&
                                            File.Exists(backportCompareUpdatePackagePath);
        });
    }

    private void ChooseBackportCompareUpdatePackage()
    {
        BrowseForPkg("Select the game-update PKG for comparison", path =>
        {
            backportCompareUpdatePackagePath = Path.GetFullPath(path);
            backportCompareUpdateName!.Text = $"Update PKG: {Path.GetFileName(path)}";
            backportCompareReport!.Text = "Update PKG selected. Run the comparison when both package paths are correct.";
            backportCompareButton!.Enabled = !string.IsNullOrWhiteSpace(backportCompareBasePackagePath) &&
                                            File.Exists(backportCompareBasePackagePath);
        });
    }

    private async Task CompareBackportPackagesAsync()
    {
        var basePath = backportCompareBasePackagePath;
        var updatePath = backportCompareUpdatePackagePath;
        if (string.IsNullOrWhiteSpace(basePath) || !File.Exists(basePath))
        {
            backportCompareReport!.Text = "Choose an existing base-game PKG first.";
            return;
        }
        if (string.IsNullOrWhiteSpace(updatePath) || !File.Exists(updatePath))
        {
            backportCompareReport!.Text = "Choose an existing update PKG first.";
            return;
        }

        var targetText = backportTargetFirmware?.SelectedItem?.ToString()?.Trim() ?? string.Empty;
        var targetFirmware = ParseFirmwareVersion(targetText);
        if (targetFirmware is null)
        {
            backportCompareReport!.Text = "Invalid target firmware. Enter a value such as 9.00 or 12.50.";
            return;
        }

        backportCompareButton!.Enabled = false;
        backportCompareReport!.Text = "Reading both PKGs, extracting executable candidates to temporary storage, and calculating SHA-256 hashes…";
        try
        {
            var result = await new BackportPackageComparisonService().CompareAsync(
                basePath, updatePath, targetFirmware, CancellationToken.None);
            backportCompareReport!.Text = result.Report;
        }
        catch (Exception ex)
        {
            backportCompareReport!.Text = $"Package comparison failed: {ex.Message}";
        }
        finally
        {
            backportCompareButton!.Enabled =
                !string.IsNullOrWhiteSpace(backportCompareBasePackagePath) && File.Exists(backportCompareBasePackagePath) &&
                !string.IsNullOrWhiteSpace(backportCompareUpdatePackagePath) && File.Exists(backportCompareUpdatePackagePath);
        }
    }

    private async Task AnalyzeBackportAsync()
    {
        var targetText = backportTargetFirmware?.SelectedItem?.ToString()?.Trim() ?? string.Empty;
        var targetVersion = ParseFirmwareVersion(targetText);
        if (targetVersion is null)
        {
            backportReport!.Text = "Invalid target firmware. Enter a value such as 9.00 or 12.50.";
            return;
        }

        var sourceKind = backportSourceKind;
        var sourceKey = GetBackportSourceKey();
        if (sourceKey is null)
        {
            backportReport!.Text = sourceKind == "folder"
                ? "Choose an extracted game / PS4 dump folder first."
                : "Choose a PKG first.";
            return;
        }

        var uri = backportPackageUri;
        var folderPath = backportFolderPath;
        backportAnalyzeButton!.Enabled = false;
        backportBuildButton!.Enabled = false;
        lastBackportAudit = null;
        lastBackportAuditSourceKey = null;
        backportReport!.Text = sourceKind == "folder"
            ? "Locating sce_sys/param.sfo and scanning the extracted game / dump…"
            : "Reading PKG metadata and listing executable entries…";
        string? temporaryPath = null;
        try
        {
            BackportAuditResult result;
            if (sourceKind == "folder")
            {
                result = await new BackportAuditService().AnalyzeFolderAsync(
                    folderPath!, targetVersion, CancellationToken.None);
            }
            else
            {
                string packagePath;
                if (uri is null) throw new InvalidOperationException("The selected PKG source is no longer available. Choose it again.");
                if (IsLocalFileUri(uri))
                {
                    packagePath = uri.Path ?? throw new IOException("The selected PKG path is missing.");
                }
                else
                {
                    temporaryPath = Path.Combine(CacheDir!.AbsolutePath, $"backport-{Guid.NewGuid():N}.pkg");
                    await CopyFromUriAsync(uri, temporaryPath, CancellationToken.None);
                    packagePath = temporaryPath;
                }
                backportReport.Text = "Scanning executable files (SELF / ELF)…\nLarge files are checked with bounded memory.";
                result = await new BackportAuditService().AnalyzeAsync(packagePath, targetVersion);
            }

            lastBackportAudit = result;
            lastBackportAuditSourceKey = sourceKey;
            backportReport.Text = result.Report;
            backportBuildButton!.Enabled = CanAttemptBackportBuild();
        }
        catch (Exception ex)
        {
            lastBackportAudit = null;
            lastBackportAuditSourceKey = null;
            backportReport!.Text = $"Backport audit failed: {ex.Message}";
            backportBuildButton!.Enabled = false;
        }
        finally
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
            backportAnalyzeButton!.Enabled = true;
        }
    }

    // Keep the Build action tappable after an audit even when the source is
    // unsupported. The click then explains the exact blocker instead of
    // looking like a dead button.
    private bool CanAttemptBackportBuild() =>
        lastBackportAudit is not null &&
        lastBackportAuditSourceKey is not null &&
        lastBackportAuditSourceKey == GetBackportSourceKey() &&
        !string.IsNullOrWhiteSpace(backportOutputDirectory) &&
        Directory.Exists(backportOutputDirectory);

    private bool IsBackportAuditBuildEligible() =>
        lastBackportAudit is
        {
            CategoryCode: "gd",
            UnrecognizedFiles: 0,
            NotScannedCandidates: 0
        } && lastBackportAudit.SelfFiles == lastBackportAudit.PlainFselfFiles + lastBackportAudit.PreservedSelfFiles &&
             (lastBackportAudit.PlainElfFiles > 0 || lastBackportAudit.PlainFselfFiles > 0) &&
             lastBackportAudit.SourceKind == backportSourceKind &&
             lastBackportAuditSourceKey is not null &&
             lastBackportAuditSourceKey == GetBackportSourceKey() &&
             !string.IsNullOrWhiteSpace(backportOutputDirectory) && Directory.Exists(backportOutputDirectory);

    private void ChooseBackportOutputFolder()
    {
        BrowseForFolder("Choose where to save the backported fake PKG", path =>
        {
            backportOutputDirectory = path;
            GetPrefs().Edit()!.PutString("backport_output_directory", path).Apply();
            backportOutputName!.Text = path;
            backportBuildButton!.Enabled = CanAttemptBackportBuild();
        });
    }

    private async Task BuildBackportAsync()
    {
        var sourceKey = GetBackportSourceKey();
        if (sourceKey is null)
        {
            backportReport!.Text = backportSourceKind == "folder" ? "Choose an extracted game / PS4 dump folder first." : "Choose a PKG first.";
            return;
        }
        if (string.IsNullOrWhiteSpace(backportOutputDirectory) || !Directory.Exists(backportOutputDirectory))
        {
            backportReport!.Text = "Choose an existing output folder first.";
            return;
        }
        var targetText = backportTargetFirmware?.SelectedItem?.ToString()?.Trim() ?? string.Empty;
        if (ParseFirmwareVersion(targetText) is null)
        {
            backportReport!.Text = "Invalid target firmware. Enter a value such as 9.00.";
            return;
        }
        if (lastBackportAudit is null || lastBackportAuditSourceKey != sourceKey)
        {
            backportReport!.Text = "Run the deep compatibility audit again for the currently selected source before building.";
            return;
        }
        var isUpdateSource = string.Equals(lastBackportAudit.CategoryCode, "gp", StringComparison.OrdinalIgnoreCase);
        if (isUpdateSource)
        {
            const string reason = "Update Backport is paused in this release. First validate that a Base Game (CATEGORY=gd) backport boots on the target firmware.";
            backportReport!.Text = "UPDATE BUILD PAUSED — " + reason;
            new AlertDialog.Builder(this)
                .SetTitle("Base Game validation first")
                .SetMessage(reason + "\n\nNo output PKG was created and the source was not modified.")
                .SetPositiveButton("OK", (_, _) => { })
                .Show();
            return;
        }
        if (!IsBackportAuditBuildEligible())
        {
            var audit = lastBackportAudit;
            var reason = audit is null
                ? "No completed audit is available. Run the deep source audit again."
                : audit.CategoryCode != "gd"
                    ? $"This package is CATEGORY={audit.CategoryCode}; the selected builder does not support it."
                    : audit.SelfFiles > audit.PlainFselfFiles + audit.PreservedSelfFiles
                        ? $"The audit found {audit.SelfFiles - audit.PlainFselfFiles - audit.PreservedSelfFiles} SELF file(s) that are encrypted, compressed, retail, or use an unsupported layout. Only plaintext fake-SELF payloads can be unwrapped; building is blocked."
                        : audit.UnrecognizedFiles > 0 || audit.NotScannedCandidates > 0
                            ? $"The audit found {audit.UnrecognizedFiles} unrecognized and {audit.NotScannedCandidates} unscanned candidate file(s). Resolve these before building."
                            : audit.PlainElfFiles == 0 && audit.PlainFselfFiles == 0
                                ? "No supported plain ELF or plaintext fake-SELF executable was found."
                                : "The current source, target, or output selection no longer matches the completed audit. Run the audit again.";
            backportReport!.Text = "BUILD NOT STARTED — " + reason;
            new AlertDialog.Builder(this)
                .SetTitle("Build unavailable")
                .SetMessage(reason + "\n\nNo output PKG was created and the source files were not modified.")
                .SetPositiveButton("OK", (_, _) => { })
                .Show();
            return;
        }

        var sourceKind = backportSourceKind;
        var uri = backportPackageUri;
        var folderPath = backportFolderPath;
        backportBuildButton!.Enabled = false;
        backportAnalyzeButton!.Enabled = false;
        string? temporaryPackage = null;
        try
        {
            var reporter = new Progress<string>(message => RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed) backportReport!.Text = message;
            }));

            backportReport!.Text = sourceKind == "folder"
                ? "Preparing a separate writable copy of the extracted game / dump…"
                : "Preparing a constrained backport build…";

            BackportBuildResult result;
            var builder = new BackportBuildService();
            if (sourceKind == "folder")
            {
                result = await builder.BuildFromFolderAsync(
                    folderPath!, backportOutputDirectory, CacheDir!.AbsolutePath, targetText, reporter, CancellationToken.None);
            }
            else
            {
                if (uri is null) throw new InvalidOperationException("The selected PKG source is no longer available. Choose it again.");
                string packagePath;
                if (IsLocalFileUri(uri))
                    packagePath = uri.Path ?? throw new IOException("The selected PKG path is missing.");
                else
                {
                    temporaryPackage = Path.Combine(CacheDir!.AbsolutePath, $"backport-build-{Guid.NewGuid():N}.pkg");
                    await CopyFromUriAsync(uri, temporaryPackage, CancellationToken.None);
                    packagePath = temporaryPackage;
                }
                result = await builder.BuildAsync(
                    packagePath, backportOutputDirectory, CacheDir!.AbsolutePath, targetText, reporter, CancellationToken.None);
            }

            backportReport.Text = result.Report;
            new AlertDialog.Builder(this)
                .SetTitle("Backport build completed")
                .SetMessage($"Created and verified a HEN/fake PKG:\n{result.OutputPath}\n\nELF files modified: {result.PatchedElfFiles}\nDynamic modules retained unchanged: {result.UnmodifiedDynamicModuleFiles}\nPackage size: {FormatSize(result.OutputSize)}\n\nThis does not prove the game will boot on the target firmware; test it on a backed-up jailbroken PS4.")
                .SetPositiveButton("OK", (_, _) => { })
                .Show();
        }
        catch (Exception ex)
        {
            backportReport!.Text = $"Backport build blocked or failed: {ex.Message}";
            new AlertDialog.Builder(this)
                .SetTitle("Backport build not completed")
                .SetMessage(ex.Message)
                .SetPositiveButton("OK", (_, _) => { })
                .Show();
        }
        finally
        {
            if (temporaryPackage is not null) TryDelete(temporaryPackage);
            backportAnalyzeButton!.Enabled = true;
            backportBuildButton!.Enabled = CanAttemptBackportBuild();
        }
    }

    private static Version? ParseFirmwareVersion(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Trim().Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) || major < 0)
            return null;
        var minor = 0;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor) || minor < 0)
                return null;
            // Normalize two-digit firmware suffixes for numeric comparison
            // (for example 7.55 becomes 7.550 comparison units).
            if (parts[1].Length == 1) minor *= 100;
            else if (parts[1].Length == 2) minor *= 10;
        }
        return new Version(major, minor);
    }

    private static string OrUnavailable(string value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;

    private string GetDisplayName(Uri uri)
    {
        if (IsLocalFileUri(uri)) return Path.GetFileName(uri.Path ?? string.Empty);
        using var cursor = ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
        return cursor is not null && cursor.MoveToFirst()
            ? cursor.GetString(cursor.GetColumnIndex(IOpenableColumns.DisplayName)) ?? "Selected PKG"
            : "Selected PKG";
    }

    private string GetTreeDisplayName(Uri treeUri)
    {
        if (IsLocalFileUri(treeUri))
        {
            var path = treeUri.Path ?? string.Empty;
            return new DirectoryInfo(path).Name is { Length: > 0 } name ? name : path;
        }
        try
        {
            var documentId = DocumentsContract.GetTreeDocumentId(treeUri);
            var documentUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, documentId);
            using var cursor = ContentResolver?.Query(
                documentUri,
                [DocumentsContract.Document.ColumnDisplayName],
                null,
                null,
                null);
            return cursor is not null && cursor.MoveToFirst()
                ? cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDisplayName)) ?? "Selected extracted folder"
                : "Selected extracted folder";
        }
        catch
        {
            // Some SAF providers reject metadata queries for tree roots. Folder
            // selection itself is valid, so keep the URI and show a generic name.
            return "Selected extracted folder";
        }
    }

    private async Task ExtractAsync(IReadOnlySet<string>? explicitIncludedPaths = null, Uri? destinationOverride = null)
    {
        var outputFolderUri = destinationOverride ?? selectedFolderUri;
        if (selectedPackageUri is null || outputFolderUri is null) return;
        HashSet<string>? includedPaths = explicitIncludedPaths is null ? null : new HashSet<string>(explicitIncludedPaths, StringComparer.OrdinalIgnoreCase);
        if (includedPaths is null && pkgFileSelectionLoaded)
        {
            includedPaths = new HashSet<string>(selectedPkgFilePaths, StringComparer.OrdinalIgnoreCase);
            if (includedPaths.Count == 0)
            {
                status!.Text = "Select at least one PKG file to extract.";
                return;
            }
            pkgFileSelectionStatus!.Text = $"{includedPaths.Count:N0} of {pkgFileEntries.Count:N0} PKG files selected.";
        }
        extractionCancellation?.Dispose();
        extractionCancellation = new CancellationTokenSource();
        var token = extractionCancellation.Token;
        string? extractionTempPath = null;
        status!.Text = "Extracting…";
        GetPrefs().Edit()!.PutString("extract_state", "running").PutString("extract_message", status.Text).PutInt("extract_percent", 0).Apply();
        progress!.Visibility = ViewStates.Visible;
        cancelButton!.Visibility = ViewStates.Visible;
        try
        {
            var packagePath = selectedPackagePath;
            if (packagePath is null && IsLocalFileUri(selectedPackageUri))
                packagePath = selectedPackageUri.Path;
            if (packagePath is null)
            {
                extractionTempPath = Path.Combine(CacheDir!.AbsolutePath, $"pkg-{Guid.NewGuid():N}.pkg");
                await CopyFromUriAsync(selectedPackageUri, extractionTempPath, token);
                packagePath = extractionTempPath;
            }
            await using var input = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true);
            IExtractionDestination destination = IsLocalFileUri(outputFolderUri)
                ? new LocalExtractionDestination(outputFolderUri.Path ?? throw new IOException("The extraction destination path is missing."))
                : new SafExtractionDestination(ContentResolver!, outputFolderUri);
            var report = new Progress<ExtractionProgress>(p =>
            {
                if (p.BytesTotal is > 0)
                {
                    progress!.Indeterminate = false;
                    progress.Progress = (int)Math.Clamp(p.BytesCompleted * 100d / p.BytesTotal.Value, 0, 100);
                }
                else
                {
                    progress!.Indeterminate = true;
                }
                status!.Text = p.FilesTotal is > 0
                    ? $"{p.State}: {p.FilesCompleted}/{p.FilesTotal} files · {p.BytesCompleted:N0} bytes"
                    : $"{p.State}: {p.CurrentPath ?? ""}";
                var percent = p.BytesTotal is > 0
                    ? (int)Math.Clamp(p.BytesCompleted * 100d / p.BytesTotal.Value, 0, 100)
                    : 0;
                GetPrefs().Edit()!.PutString("extract_state", "running").PutString("extract_message", status.Text).PutInt("extract_percent", percent).Apply();
            });
            var result = await new OpenOrbisPkgExtractor().ExtractAsync(
                new ExtractionRequest(input, "", Passcode: null, Destination: destination, IncludedPaths: includedPaths), report, token);
            status!.Text = $"Finished: {result.FilesExtracted} files · {result.BytesExtracted:N0} bytes";
            GetPrefs().Edit()!.PutString("extract_state", "complete").PutString("extract_message", status.Text).PutInt("extract_percent", 100).Apply();
        }
        catch (OperationCanceledException)
        {
            status!.Text = "Extraction cancelled.";
            GetPrefs().Edit()!.PutString("extract_state", "failed").PutString("extract_message", status.Text).Apply();
        }
        catch (Exception ex)
        {
            status!.Text = $"Extraction failed: {ex.Message}";
            GetPrefs().Edit()!.PutString("extract_state", "failed").PutString("extract_message", status.Text).Apply();
        }
        finally
        {
            progress!.Progress = 0;
            progress.Indeterminate = true;
            progress!.Visibility = ViewStates.Gone;
            cancelButton!.Visibility = ViewStates.Gone;
            extractionCancellation?.Dispose();
            extractionCancellation = null;
            if (extractionTempPath is not null) TryDelete(extractionTempPath);
            selectedPackagePath = null;
            extractButton!.Enabled = selectedPackageUri is not null && selectedFolderUri is not null;
        }
    }

    private async Task LoadPkgFileListAsync()
    {
        if (selectedPackageUri is null || pkgFileList is null) return;
        browsePkgFilesButton!.Enabled = false;
        pkgFileSelectionStatus!.Text = "Reading the PKG file table…";
        string? tempPath = null;
        try
        {
            string packagePath;
            if (IsLocalFileUri(selectedPackageUri))
                packagePath = selectedPackageUri.Path ?? throw new IOException("The selected PKG path is missing.");
            else
            {
                tempPath = Path.Combine(CacheDir!.AbsolutePath, $"pkg-{Guid.NewGuid():N}.pkg");
                await CopyFromUriAsync(selectedPackageUri, tempPath, CancellationToken.None);
                packagePath = tempPath;
            }

            await using var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true);
            pkgFileEntries = await new OpenOrbisPkgExtractor().ListFilesAsync(package);
            selectedPkgFilePaths.Clear();
            pkgBrowserCurrentDirectory = "";
            pkgFileList.Visibility = ViewStates.Visible;
            pkgFileSearch!.Enabled = true;
            pkgFileSelectionLoaded = true;
            ApplyPkgFileFilter();
            singleFileExtractButton!.Enabled = false;
        }
        catch (Exception ex)
        {
            pkgFileSelectionStatus!.Text = $"Could not list PKG files: {ex.Message}";
            singleFileExtractButton!.Enabled = false;
        }
        finally
        {
            if (tempPath is not null) TryDelete(tempPath);
            browsePkgFilesButton!.Enabled = selectedPackageUri is not null;
        }
    }

    private void ApplyPkgFileFilter()
    {
        if (pkgFileList is null || pkgFileSearch is null) return;
        var query = pkgFileSearch.Text?.Trim() ?? string.Empty;
        var prefix = string.IsNullOrEmpty(pkgBrowserCurrentDirectory) ? "" : pkgBrowserCurrentDirectory.TrimEnd('/') + "/";
        var folders = new Dictionary<string, PkgBrowserItem>(StringComparer.OrdinalIgnoreCase);
        var files = new List<PkgBrowserItem>();

        foreach (var entry in pkgFileEntries)
        {
            var path = entry.RelativePath.Replace('\\', '/').TrimStart('/');
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var remainder = path.Substring(prefix.Length);
            if (remainder.Length == 0) continue;
            var slash = remainder.IndexOf('/');
            if (slash >= 0)
            {
                var folderName = remainder.Substring(0, slash);
                var folderPath = prefix + folderName;
                folders.TryAdd(folderPath, new PkgBrowserItem(folderName, folderPath, true, 0));
            }
            else
            {
                files.Add(new PkgBrowserItem(remainder, path, false, entry.Size));
            }
        }

        var items = folders.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Concat(files.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            .Where(x => query.Length == 0 || x.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || x.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        visiblePkgBrowserItems = items;
        visiblePkgFileEntries = pkgFileEntries.Where(x => query.Length == 0 || x.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        pkgFileList.RemoveAllViews();
        foreach (var item in items)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
            row.SetBackgroundColor(Color.ParseColor("#1B2431"));

            var selectedCount = item.IsDirectory ? GetSelectedFileCountInFolder(item.RelativePath) : (selectedPkgFilePaths.Contains(item.RelativePath) ? 1 : 0);
            var totalCount = item.IsDirectory ? GetFileCountInFolder(item.RelativePath) : 1;
            var check = new CheckBox(this) { Checked = IsPkgBrowserItemChecked(item) };
            check.ContentDescription = item.IsDirectory ? $"Select folder {item.Name}" : $"Select file {item.Name}";
            check.CheckedChange += (_, args) => SetPkgBrowserItemSelected(item, args.IsChecked);
            row.AddView(check, new LinearLayout.LayoutParams(Dp(52), ViewGroup.LayoutParams.WrapContent));

            var labelText = item.IsDirectory
                ? $"📁  {item.Name}/" + (totalCount > 0 && selectedCount > 0 && selectedCount < totalCount ? $"   ·   {selectedCount}/{totalCount} selected" : "")
                : $"📄  {item.Name}   ·   {FormatSize(item.Size)}";
            var label = MakeText(labelText, 14, item.IsDirectory ? "#E8EDF5" : "#D6DBE5");
            label.Gravity = GravityFlags.CenterVertical;
            label.SetPadding(Dp(4), Dp(10), Dp(4), Dp(10));
            label.Click += (_, _) => HandlePkgBrowserItemAction(item);
            label.ContentDescription = item.IsDirectory ? $"Open folder {item.Name}" : $"Open {item.Name} with an Android app";
            row.AddView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            pkgFileList.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            var divider = new View(this);
            divider.SetBackgroundColor(Color.ParseColor("#303B4B"));
            pkgFileList.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(1)));
        }

        pkgBrowserPath!.Text = string.IsNullOrEmpty(pkgBrowserCurrentDirectory) ? "PKG root" : "PKG root / " + pkgBrowserCurrentDirectory;
        pkgBrowserUpButton!.Enabled = !string.IsNullOrEmpty(pkgBrowserCurrentDirectory);
        var folderCount = items.Count(x => x.IsDirectory);
        var fileCount = items.Count(x => !x.IsDirectory);
        pkgFileSelectionStatus!.Text = $"{folderCount} folder(s) · {fileCount} file(s) here · {selectedPkgFilePaths.Count} selected overall";
        singleFileExtractButton!.Enabled = selectedPkgFilePaths.Count > 0;
        singleFileExtractButton.Text = selectedPkgFilePaths.Count > 0
            ? $"Extract selected ({selectedPkgFilePaths.Count:N0})"
            : "Extract selected files";
    }

    private void HandlePkgBrowserItemAction(PkgBrowserItem item)
    {
        if (item.IsDirectory)
        {
            pkgBrowserCurrentDirectory = item.RelativePath;
            if (pkgFileSearch is not null) pkgFileSearch.Text = string.Empty;
            ApplyPkgFileFilter();
            return;
        }
        _ = OpenPkgFileWithSystemAsync(item);
    }

    private bool IsPkgBrowserItemChecked(PkgBrowserItem item)
    {
        if (!item.IsDirectory) return selectedPkgFilePaths.Contains(item.RelativePath);
        var paths = GetPkgFilePathsInFolder(item.RelativePath);
        return paths.Count > 0 && paths.All(selectedPkgFilePaths.Contains);
    }

    private int GetFileCountInFolder(string folderPath) => GetPkgFilePathsInFolder(folderPath).Count;

    private int GetSelectedFileCountInFolder(string folderPath) => GetPkgFilePathsInFolder(folderPath).Count(selectedPkgFilePaths.Contains);

    private List<string> GetPkgFilePathsInFolder(string folderPath)
    {
        var prefix = folderPath.Replace('\\', '/').TrimEnd('/') + "/";
        return pkgFileEntries
            .Select(entry => entry.RelativePath.Replace('\\', '/').TrimStart('/'))
            .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void SetPkgBrowserItemSelected(PkgBrowserItem item, bool selected)
    {
        if (item.IsDirectory)
        {
            foreach (var path in GetPkgFilePathsInFolder(item.RelativePath))
            {
                if (selected) selectedPkgFilePaths.Add(path);
                else selectedPkgFilePaths.Remove(path);
            }
        }
        else if (selected)
        {
            selectedPkgFilePaths.Add(item.RelativePath);
        }
        else
        {
            selectedPkgFilePaths.Remove(item.RelativePath);
        }
        ApplyPkgFileFilter();
    }

    private void NavigatePkgBrowserUp()
    {
        if (string.IsNullOrEmpty(pkgBrowserCurrentDirectory)) return;
        var slash = pkgBrowserCurrentDirectory.LastIndexOf('/');
        pkgBrowserCurrentDirectory = slash < 0 ? "" : pkgBrowserCurrentDirectory.Substring(0, slash);
        if (pkgFileSearch is not null) pkgFileSearch.Text = string.Empty;
        ApplyPkgFileFilter();
    }


    private void SelectAllPkgFiles()
    {
        var prefix = string.IsNullOrEmpty(pkgBrowserCurrentDirectory) ? "" : pkgBrowserCurrentDirectory.TrimEnd('/') + "/";
        foreach (var entry in pkgFileEntries)
        {
            var path = entry.RelativePath.Replace('\\', '/').TrimStart('/');
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) selectedPkgFilePaths.Add(path);
        }
        ApplyPkgFileFilter();
    }

    private void ClearPkgFileSelection()
    {
        selectedPkgFilePaths.Clear();
        ApplyPkgFileFilter();
    }

    private void ExtractSelectedPkgFiles()
    {
        if (selectedPackageUri is null || selectedPkgFilePaths.Count == 0)
        {
            Toast.MakeText(this, "Select at least one file or folder first.", ToastLength.Short)?.Show();
            return;
        }
        var paths = new HashSet<string>(selectedPkgFilePaths, StringComparer.OrdinalIgnoreCase);
        BrowseForFolder("Choose where to extract the selected PKG files", destinationPath =>
        {
            var destinationUri = Uri.FromFile(new Java.IO.File(destinationPath));
            ShowPage("Extract");
            status!.Text = $"Extracting {paths.Count:N0} selected PKG file(s)…";
            _ = ExtractAsync(paths, destinationUri);
        });
    }

    private async Task OpenPkgFileWithSystemAsync(PkgBrowserItem item)
    {
        if (selectedPackageUri is null) return;
        if (item.Size > 512L * 1024 * 1024)
        {
            new AlertDialog.Builder(this)
                .SetTitle("Large file")
                .SetMessage($"{item.Name} is {FormatSize(item.Size)}. Opening it requires extracting a temporary copy first. Continue?")
                .SetNegativeButton("Cancel", (_, _) => { })
                .SetPositiveButton("Continue", (_, _) => _ = ExtractAndOpenPkgFileAsync(item))
                .Show();
            return;
        }
        await ExtractAndOpenPkgFileAsync(item);
    }

    private async Task ExtractAndOpenPkgFileAsync(PkgBrowserItem item)
    {
        string? temporaryPackage = null;
        var openRoot = Path.Combine(CacheDir!.AbsolutePath, "pkg-open");
        var token = Guid.NewGuid().ToString("N");
        var outputDirectory = Path.Combine(openRoot, token);
        try
        {
            string packagePath;
            if (IsLocalFileUri(selectedPackageUri!))
                packagePath = selectedPackageUri!.Path ?? throw new IOException("The selected PKG path is missing.");
            else
            {
                temporaryPackage = Path.Combine(CacheDir!.AbsolutePath, $"pkg-open-source-{token}.pkg");
                await CopyFromUriAsync(selectedPackageUri!, temporaryPackage, CancellationToken.None);
                packagePath = temporaryPackage;
            }

            Directory.CreateDirectory(outputDirectory);
            pkgFileSelectionStatus!.Text = $"Extracting {item.RelativePath} for Android…";
            await using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true))
            {
                var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.RelativePath };
                await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(package, outputDirectory, IncludedPaths: included),
                    cancellationToken: CancellationToken.None);
            }

            var extractedPath = SafeExtractionPath.Resolve(outputDirectory, item.RelativePath);
            if (!File.Exists(extractedPath)) throw new FileNotFoundException("The selected PKG entry was not extracted.", extractedPath);
            var contentUri = PkgOpenFileProvider.RegisterFile(this, extractedPath);
            var extension = Path.GetExtension(item.Name).TrimStart('.').ToLowerInvariant();
            var mimeType = global::Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension) ?? "*/*";
            var viewIntent = new Intent(Intent.ActionView);
            viewIntent.SetDataAndType(contentUri, mimeType);
            viewIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
            viewIntent.ClipData = ClipData.NewUri(ContentResolver, item.Name, contentUri);
            StartActivity(Intent.CreateChooser(viewIntent, $"Open {item.Name} with"));
            pkgFileSelectionStatus!.Text = $"Opened Android app chooser for {item.Name}.";
        }
        catch (Exception ex)
        {
            pkgFileSelectionStatus!.Text = $"Could not open {item.Name}: {ex.Message}";
            Toast.MakeText(this, $"Could not open file: {ex.Message}", ToastLength.Long)?.Show();
            try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch { }
        }
        finally
        {
            if (temporaryPackage is not null) TryDelete(temporaryPackage);
        }
    }


    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} B" : $"{size:0.##} {units[unit]}";
    }

    private async Task CopyFromUriAsync(Uri uri, string path, CancellationToken token)
    {
        using var source = OpenUriInputStream(uri);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, true);
        await source.CopyToAsync(output, 256 * 1024, token);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private global::Android.Content.ISharedPreferences GetPrefs() =>
        GetSharedPreferences("pkg_manager_state", FileCreationMode.Private)!;

    private void SaveUri(string key, Uri uri) => GetPrefs().Edit()!.PutString(key, uri.ToString()).Apply();

    private void SaveRepackState(string state, string message, int percent) => GetPrefs().Edit()!
        .PutString("repack_state", state)
        .PutString("repack_message", message)
        .PutInt("repack_percent", Math.Clamp(percent, 0, 100))
        .Apply();

    private static bool TryGetPercentFromMessage(string message, out int percent)
    {
        percent = 0;
        var marker = message.LastIndexOf(": ", StringComparison.Ordinal);
        return marker >= 0 && message.EndsWith('%') &&
               int.TryParse(message.AsSpan(marker + 2, message.Length - marker - 3), out percent);
    }

    private int GetPercentFromMessage(string message) =>
        TryGetPercentFromMessage(message, out var percent) ? percent : 0;

    private void RestoreSavedState()
    {
        var prefs = GetPrefs();
        Uri? ReadUri(string key)
        {
            var value = prefs.GetString(key, null);
            if (string.IsNullOrWhiteSpace(value)) return null;
            try { return Uri.Parse(value); } catch { return null; }
        }

        selectedPackageUri = ReadUri("package_uri");
        selectedFolderUri = ReadUri("extract_folder_uri");
        backportPackageUri = ReadUri("backport_package_uri");
        backportFolderPath = prefs.GetString("backport_folder_path", null);
        backportSourceKind = prefs.GetString("backport_source_kind", "pkg") ?? "pkg";
        if (backportSourceKind == "folder" && !string.IsNullOrWhiteSpace(backportFolderPath) && Directory.Exists(backportFolderPath))
            backportPackageName!.Text = "Previously selected extracted game / PS4 dump folder restored. Run the audit again.";
        backportOutputDirectory = prefs.GetString("backport_output_directory", null);
        if (!string.IsNullOrWhiteSpace(backportOutputDirectory) && Directory.Exists(backportOutputDirectory))
            backportOutputName!.Text = backportOutputDirectory;
        backportCompareBasePackagePath = prefs.GetString("backport_update_base_pkg_path", null);
        if (!string.IsNullOrWhiteSpace(backportCompareBasePackagePath) && File.Exists(backportCompareBasePackagePath))
            backportCompareBaseName!.Text = "Base game PKG: " + Path.GetFileName(backportCompareBasePackagePath);
        if (backportSourceKind != "folder" && backportPackageUri is not null)
            backportPackageName!.Text = "Previously selected PKG restored. Run analysis to inspect it again.";
        foreach (var section in sections)
        {
            section.Source = ReadUri(section.Prefix + "repack_source_uri");
            section.Output = ReadUri(section.Prefix + "repack_output_uri");
            section.Base = ReadUri(section.Prefix + "base_game_uri");
            section.MergeUpdate = ReadUri(section.Prefix + "merge_update_uri");
            section.Dlc.Clear();
            foreach (var line in (prefs.GetString(section.Prefix + "merge_dlc_uris", "") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { section.Dlc.Add(Uri.Parse(line)!); } catch { }
            }
            if (section.Base is not null) section.BaseName!.Text = "Previously selected base game PKG restored";
            if (section.Source is not null) section.SourceName!.Text = "Previously selected folder restored";
            if (section.Output is not null) section.OutputName!.Text = "Previously selected output folder restored";
            if (section.MergeUpdate is not null) section.UpdateName!.Text = "Previously selected update folder restored";
            if (section.Dlc.Count > 0) section.DlcName!.Text = $"{section.Dlc.Count} DLC folder(s) restored";
            section.BuildButton!.Enabled = BuildReady(section);
            section.Gp4Button!.Enabled = section.Source is not null;
        }
        if (selectedPackageUri is not null)
            SetPackageNameText("A package selection was saved. Choose the PKG again to load it for inspection or extraction.");
        if (selectedFolderUri is not null)
            destinationName!.Text = "Previously selected extraction folder restored";
        extractButton!.Enabled = selectedPackageUri is not null && selectedFolderUri is not null;
        browsePkgFilesButton!.Enabled = selectedPackageUri is not null;

        var state = prefs.GetString("repack_state", "") ?? "";
        var message = prefs.GetString("repack_message", "") ?? "";
        var savedPercent = Math.Clamp(prefs.GetInt("repack_percent", 0), 0, 100);
        repackProgress!.Progress = savedPercent;
        if (state is "running" or "interrupted" or "complete" or "failed")
        {
            repackProgress.Indeterminate = false;
            repackProgress.Visibility = ViewStates.Visible;
        }
        var extractionMessage = prefs.GetString("extract_message", "") ?? "";
        var extractionState = prefs.GetString("extract_state", "") ?? "";
        var extractionPercent = Math.Clamp(prefs.GetInt("extract_percent", 0), 0, 100);
        if (extractionState == "running")
        {
            extractionMessage = $"Previous extraction was interrupted ({extractionPercent}%). Select Extract to run it again.";
            prefs.Edit()!.PutString("extract_state", "interrupted").PutString("extract_message", extractionMessage).Apply();
        }
        if (!string.IsNullOrWhiteSpace(extractionMessage)) status!.Text = extractionMessage;
        if (extractionState is "running" or "interrupted" or "complete" or "failed")
        {
            progress!.Progress = extractionPercent;
            progress.Indeterminate = false;
            progress.Visibility = ViewStates.Visible;
        }
        if (state == "running" && !RepackForegroundService.IsActive)
        {
            message = $"Previous repack was interrupted ({savedPercent}%). It cannot resume; choose Rebuild to start again.";
            SaveRepackState("interrupted", message, savedPercent);
        }
        if (!string.IsNullOrWhiteSpace(message)) repackStatus!.Text = message;
    }

    private void CleanupAbandonedCacheFiles()
    {
        if (RepackForegroundService.IsActive) return;
        try
        {
            var openRoot = Path.Combine(CacheDir!.AbsolutePath, "pkg-open");
            if (Directory.Exists(openRoot)) Directory.Delete(openRoot, recursive: true);
            foreach (var file in Directory.EnumerateFiles(CacheDir.AbsolutePath))
            {
                var name = Path.GetFileName(file);
                var packageTemp = name.StartsWith("pkg-", StringComparison.Ordinal) ||
                                  name.StartsWith("rebuilt-", StringComparison.Ordinal);
                if (packageTemp && name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch { }

        if (repackOutputUri is null) return;
        try
        {
            var rootId = DocumentsContract.GetTreeDocumentId(repackOutputUri);
            var children = DocumentsContract.BuildChildDocumentsUriUsingTree(repackOutputUri, rootId);
            var abandoned = new List<Uri>();
            using (var cursor = ContentResolver!.Query(children,
                [DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName], null, null, null))
            {
                if (cursor is not null)
                {
                    while (cursor.MoveToNext())
                    {
                        var name = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDisplayName));
                        if (!name.StartsWith(".rebuilt-", StringComparison.Ordinal) || !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                        var id = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDocumentId));
                        abandoned.Add(DocumentsContract.BuildDocumentUriUsingTree(repackOutputUri, id)!);
                    }
                }
            }
            foreach (var uri in abandoned)
                try { DocumentsContract.DeleteDocument(ContentResolver!, uri); } catch { }
        }
        catch { }
    }

    private sealed class ClickAction(Action action) : Java.Lang.Object, View.IOnClickListener
    {
        public void OnClick(View? view) => action();
    }
}
