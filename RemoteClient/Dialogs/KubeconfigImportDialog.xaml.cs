using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Nubis;

/// <summary>kubeconfig 에서 context 를 골라 클러스터로 가져오는 창</summary>
public partial class KubeconfigImportDialog : Window
{
    /// <summary>목록의 context 한 줄</summary>
    public sealed class Row : INotifyPropertyChanged
    {
        public required KubeContext Context { get; init; }
        public string Name => Context.Name;
        public required string Badge { get; init; }
        public required string Detail { get; init; }
        public string Note { get; init; } = "";
        /// <summary>가져올 수 없는 이유 (인증 파일 검사에 걸렸을 때 — 목록에 줄바꿈해서 보인다)</summary>
        public string Reason { get; init; } = "";
        /// <summary>exec 인증 명령 (있으면 가져오기 전에 명령·인자를 보여 주고 확인받는다)</summary>
        public string? ExecCommand { get; init; }
        /// <summary>auth-provider 이름 (있으면 exec 처럼 설정을 보여 주고 확인받는다)</summary>
        public string? AuthProvider { get; init; }
        /// <summary>전송 보안·라우팅 위험 옵션(proxy-url · insecure-skip-tls-verify · tls-server-name)</summary>
        public IReadOnlyList<string> TransportRisks { get; init; } = Array.Empty<string>();
        public bool NeedsAuthConfirm => ExecCommand != null || AuthProvider != null;
        public bool CanImport { get; init; } = true;
        /// <summary>같은 context·서버로 이미 있는 직접 가져온 클러스터 — 고르면 새로 만들지 않고 이것의 인증(kubeconfig)만 갱신한다</summary>
        public K8sCluster? Refresh { get; init; }
        private bool _selected;
        public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>한 번 읽은 결과 (목록과 가져오기가 같은 내용을 쓰게 함께 둔다). Doc 이 null 이면 읽지 못한 것</summary>
    private sealed record LoadResult(string Yaml, string? BaseDir, KubeconfigDoc? Doc, List<Row> Rows, string? Message, bool Pasted = false, IReadOnlyList<string>? AllowedDirs = null);

    private LoadResult _loaded = new("", null, null, new(), null);
    private List<Row> _rows = new();
    private List<K8sCluster>? _result;

    /// <summary>"파일..." 로 고른 파일 (다른 곳을 봤다가 돌아오면 다시 읽는다)</summary>
    private string? _pickedFile;
    private RadioButton? _curSource, _prevSource;
    /// <summary>같은 원본을 다시 읽을 때(붙여넣기 수정) 유지할 체크 선택. 원본을 바꾸면 null</summary>
    private HashSet<string>? _remembered;

    /// <summary>붙여넣기 디바운스 — 글자마다 전체를 다시 읽지 않게</summary>
    private readonly DispatcherTimer _pasteTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    /// <summary>마지막 읽기 요청 번호 (늦게 끝난 이전 요청 결과는 버린다)</summary>
    private int _loadGen;
    private Func<LoadResult>? _pendingWork;
    private bool _closed;
    private bool _isLoading;

    // 원본 읽기·context 정보·클러스터 만들기는 MCP import_k8s_clusters 와 공용 (KubeconfigImport)
    private static string HomeConfig => KubeconfigImport.HomeConfig;

    private static string? EnvKubeconfig => KubeconfigImport.EnvKubeconfig;

    /// <summary>기본 원본: KUBECONFIG 의 파일들 (없으면 ~/.kube/config)</summary>
    private static List<string> DefaultPaths => KubeconfigImport.DefaultPaths;

    private KubeconfigImportDialog()
    {
        InitializeComponent();
        _curSource = SrcDefault;
        var paths = DefaultPaths;
        if (!string.IsNullOrWhiteSpace(EnvKubeconfig) && !(paths.Count == 1 && paths[0] == HomeConfig))
        {
            SrcDefault.Content = paths.Count == 1 ? "KUBECONFIG" : L.F("KUBECONFIG ({0}개 파일)", paths.Count);
            SrcDefault.ToolTip = string.Join("\n", paths);
        }
        _pasteTimer.Tick += (_, _) =>
        {
            _pasteTimer.Stop();
            if (SrcPaste.IsChecked == true) StartLoad(PasteWork());
        };
        Loaded += (_, _) => LoadDefault();
        Closed += (_, _) => { _closed = true; _pasteTimer.Stop(); _loadGen++; };
    }

    /// <summary>가져올 클러스터 (취소하면 null)</summary>
    public static List<K8sCluster>? Ask(Window owner)
    {
        var dlg = new KubeconfigImportDialog { Owner = owner };
        return dlg.ShowDialog() == true ? dlg._result : null;
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (PasteBox == null || sender is not RadioButton src) return;   // InitializeComponent 중
        if (src == _curSource) return;
        _prevSource = _curSource;
        _curSource = src;
        _pasteTimer.Stop();
        ResetRows("");
        PasteBox.Visibility = SrcPaste.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (src == SrcDefault) LoadDefault();
        else if (src == SrcFile)
        {
            // 파일 선택 창은 Click 에서 연다 (이미 선택된 상태에서 다시 눌러도 열리게)
            if (_pickedFile != null) LoadFile(_pickedFile);
            else { SourceText.Text = ""; ResetRows(L.T("'파일...' 을 눌러 kubeconfig 파일을 고르세요.")); }
        }
        else
        {
            SourceText.Text = L.T("kubeconfig 내용을 아래에 붙여 넣으세요. 인증서를 파일 경로로 가리키면 파일로 가져오세요.");
            StartLoad(PasteWork());
            PasteBox.Focus();
        }
    }

    private void OnFileClick(object sender, RoutedEventArgs e)
    {
        var initial = _pickedFile != null ? Path.GetDirectoryName(_pickedFile) : Path.GetDirectoryName(HomeConfig);
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("kubeconfig 파일 선택"),
            Filter = L.T("모든 파일|*.*|YAML (*.yaml;*.yml)|*.yaml;*.yml"),
            InitialDirectory = initial != null && Directory.Exists(initial) ? initial : "",
        };
        if (dlg.ShowDialog(this) == true)
        {
            _pickedFile = dlg.FileName;
            ResetRows("");
            LoadFile(_pickedFile);
        }
        // 취소: 이미 고른 파일이 있으면 그대로, 없으면 이전 원본으로 돌아간다
        else if (_pickedFile == null) (_prevSource ?? SrcDefault).IsChecked = true;
    }

    private void OnPasteChanged(object sender, TextChangedEventArgs e)
    {
        if (SrcPaste.IsChecked != true) return;
        _pasteTimer.Stop();
        _pasteTimer.Start();
    }

    private Func<LoadResult> PasteWork()
    {
        var text = PasteBox.Text;
        return () => Build(text, null, pasted: true);
    }

    private void LoadDefault()
    {
        var paths = DefaultPaths;
        if (paths.Count == 1) { LoadFile(paths[0]); return; }
        SourceText.Text = string.Join(";  ", paths);
        // 없는 파일은 kubectl 처럼 건너뛰고 나머지를 합친다
        StartLoad(() => FromSource(KubeconfigImport.ReadDefault(paths)));
    }

    private void LoadFile(string path)
    {
        SourceText.Text = path;
        StartLoad(() => FromSource(KubeconfigImport.ReadPath(path)));
    }

    private static LoadResult FromSource(KubeconfigImport.Source s) => s.Error != null ? Empty(s.Error) : Build(s.Yaml, s.BaseDir, pasted: false, allowedDirs: s.AllowedDirs);

    private static LoadResult Empty(string message) => new("", null, null, new(), message);

    /// <summary>읽어서 목록 줄을 만든다 (백그라운드 — 화면 개체는 건드리지 않는다)</summary>
    private static LoadResult Build(string yaml, string? baseDir, bool pasted = false, IReadOnlyList<string>? allowedDirs = null)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return new(yaml, baseDir, null, new(), L.T("가져올 context 가 없습니다."));
        try
        {
            var doc = Kubeconfig.Load(yaml);
            // 같은 API 서버 + context 이름이 이미 있으면 다시 가져오지 않는다 (KubeconfigImport.Describe)
            var rows = KubeconfigImport.Describe(doc, baseDir, K8sStore.All()).Select(i =>
            {
                var c = i.Context;
                // 인증 파일 참조 검사 (MCP 가져오기와 같은 규칙) — 걸리면 그 클러스터는 가져오지 않고 이유를 보인다.
                // 이미 있는 것은 가져오지 않으니 검사할 필요 없다 (인증 갱신으로 고를 수 있는 것은 새로 읽으므로 검사한다)
                var blocked = i.AlreadyImported && i.Refreshable == null ? null : KubeconfigImport.BlockedFile(doc, c.Name, baseDir, pasted, allowedDirs);
                var risks = Kubeconfig.ClusterTransportRisks(doc, c.Name);
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(c.Server)) parts.Add(c.Server);
                if (c.Namespace is { Length: > 0 } ns) parts.Add("ns " + ns);
                if (!string.IsNullOrEmpty(c.User)) parts.Add(c.User);
                if (risks.Count > 0) parts.Add("⚠ " + string.Join(", ", risks));
                return new Row
                {
                    Context = c,
                    Badge = AuthBadge(i),
                    Detail = string.Join("  ·  ", parts.Select(McpHelpers.OneLine)),   // 서버·사용자 이름은 kubeconfig 의 값
                    Note = i.Refreshable != null ? L.T("이미 있음 · 인증 갱신 가능") : i.AlreadyImported ? L.T("이미 있음") : blocked != null ? L.T("가져올 수 없음") : "",
                    Reason = blocked ?? "",
                    ExecCommand = i.ExecCommand,
                    AuthProvider = i.AuthProvider,
                    TransportRisks = risks,
                    CanImport = (!i.AlreadyImported || i.Refreshable != null) && blocked == null,
                    Refresh = i.Refreshable,
                    Selected = i.DefaultSelected && blocked == null,
                };
            }).ToList();
            return new(yaml, baseDir, doc, rows, rows.Count == 0 ? L.T("가져올 context 가 없습니다.") : null, pasted, allowedDirs);
        }
        catch (FormatException ex) { return new(yaml, baseDir, null, new(), ex.Message); }
    }

    /// <summary>context 의 인증 방식 배지 (잘라 보지 않고 원본 사용자 항목으로 — 인증서 파일은 읽지 않는다)</summary>
    private static string AuthBadge(KubeconfigImport.ContextInfo i)
    {
        var badge = new K8sCluster { AuthKind = i.Auth }.AuthBadge;
        if (i.ExecCommand is { } cmd && !Kubectl.CommandExists(cmd)) badge += " · " + L.F("{0} 없음", McpHelpers.OneLine(Path.GetFileName(cmd)));
        return badge;
    }

    /// <summary>읽기를 백그라운드로 돌리고, 마지막 요청의 결과만 목록에 반영한다</summary>
    private async void StartLoad(Func<LoadResult> work)
    {
        var gen = ++_loadGen;
        _pendingWork = work;
        SetLoading(true);
        LoadResult r;
        try { r = await Task.Run(work); }
        catch (Exception ex) { r = Empty(ex.Message); }
        if (_closed || gen != _loadGen) return;
        _pendingWork = null;
        SetLoading(false);
        Apply(r);
    }

    private void SetLoading(bool loading)
    {
        _isLoading = loading;
        OkButton.IsEnabled = !loading;
    }

    private void Apply(LoadResult r)
    {
        // 같은 원본을 다시 읽은 것이면(붙여넣기 수정) 체크 선택을 이름으로 유지한다
        // 새 목록에만 있는 이름은 기억이 없으니 기본 선택(current-context)을 그대로 둔다 — 붙여넣은 내용을 다른 kubeconfig 로 바꿔도 처음처럼 체크된다
        HashSet<string>? previous = null;
        if (_rows.Count > 0)
        {
            _remembered = _rows.Where(x => x.Selected).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            previous = _rows.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        }
        if (_remembered != null)
            foreach (var row in r.Rows)
                if (previous == null || previous.Contains(row.Name)) row.Selected = row.CanImport && _remembered.Contains(row.Name);
        _loaded = r;
        ShowList(r.Rows, r.Message);
    }

    /// <summary>원본을 바꿀 때: 목록·선택 기억을 비운다 (진행 중인 읽기 결과도 버린다)</summary>
    private void ResetRows(string message)
    {
        _loadGen++;
        _pendingWork = null;
        _remembered = null;
        _loaded = Empty(message);
        ShowList(new List<Row>(), message);
    }

    private void ShowList(List<Row> rows, string? empty)
    {
        _rows = rows;
        ContextList.ItemsSource = rows;
        EmptyText.Text = empty ?? "";
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _pendingWork != null) return;
        if (_pasteTimer.IsEnabled && SrcPaste.IsChecked == true)
        {
            _pasteTimer.Stop();
            StartLoad(PasteWork());
            return;
        }
        var picked = _rows.Where(r => r.Selected && r.CanImport).ToList();
        if (picked.Count == 0) { ShowError(L.T("가져올 context 를 하나 이상 고르세요.")); return; }
        if (_loaded.Doc is not { } doc) return;
        // 읽기 직전에 인증 파일 참조를 다시 검사한다 (목록을 만든 뒤 달라졌거나 목록 검사를 건너뛴 경로가 없게)
        foreach (var r in picked)
            if (KubeconfigImport.BlockedFile(doc, r.Context.Name, _loaded.BaseDir, _loaded.Pasted, _loaded.AllowedDirs) is { } why) { ShowError($"{McpHelpers.OneLine(r.Context.Name)}: {why}"); return; }
        // 전송 보안/라우팅 위험 옵션 확인 (proxy-url · insecure-skip-tls-verify · tls-server-name)
        if (picked.Where(r => r.TransportRisks.Count > 0).ToList() is { Count: > 0 } risky && !ConfirmTransportRisks(risky)) return;
        // exec 인증 명령 · auth-provider: 이 클러스터에 kubectl 을 실행할 때 이 PC 에서 그 명령이 실행된다 — 명령·인자·환경 변수(설정 키)를 보이고 확인받는다
        if (picked.Where(r => r.NeedsAuthConfirm).ToList() is { Count: > 0 } execs)
        {
            // 확인 창에 다 보일 수 없을 만큼 많으면 일부를 숨기지 않고 거부한다
            if (McpK8sRules.TooManyAuthConfirm(execs.Count) is { } tooManyAuth) { ShowError(tooManyAuth); return; }
            if (!ConfirmExec(doc, execs)) return;
        }
        // 로컬 파일 참조(tokenFile · client-key · certificate-authority 등): kubectl 이 그 파일을 읽어 서버로 보낸다 — 필드 · 경로 · 대상 서버를 보이고 확인받는다
        var fileRefs = picked.SelectMany(r => Kubeconfig.FileReferences(doc, r.Context.Name, _loaded.BaseDir)).ToList();
        if (KubeFileGuard.TooManyReason(fileRefs) is { } tooManyRefs) { ShowError(tooManyRefs); return; }
        if (fileRefs.Count > 0 && !ConfirmFileRefs(fileRefs)) return;
        var group = GroupBox.Text.Trim();
        var list = new List<K8sCluster>();
        foreach (var r in picked)
        {
            try
            {
                var made = KubeconfigImport.ToCluster(doc, r.Context, _loaded.BaseDir, group, _loaded.AllowedDirs);
                // 이미 있는 클러스터의 인증 갱신이면 이름·그룹·기본 네임스페이스를 유지한 채 kubeconfig 만 바꾼다
                list.Add(r.Refresh != null ? KubeconfigImport.RefreshedCluster(r.Refresh, made) : made);
            }
            // FormatException 만이 아니라 경로 해석(ArgumentException·NotSupportedException·PathTooLongException) 등도 — 처리 안 된 예외로 앱이 죽지 않게
            catch (Exception ex) { ShowError($"{McpHelpers.OneLine(r.Context.Name)}: {ex.Message}"); return; }
        }
        _result = list;
        DialogResult = true;
    }

    /// <summary>전송 보안·라우팅 위험 옵션 확인 (proxy-url · insecure-skip-tls-verify · tls-server-name). 계속하면 true</summary>
    private bool ConfirmTransportRisks(List<Row> risky)
    {
        var lines = risky.Select(r => $"{McpHelpers.OneLine(r.Context.Name)}: {string.Join(", ", r.TransportRisks.Select(McpHelpers.OneLine))}");
        return Dialog.Show(this,
            L.T("⚠ 전송 보안·라우팅 설정이 있는 클러스터가 포함되어 있습니다 (프록시·TLS 검증 생략·SNI 덮어쓰기):") +
            "\n\n" + string.Join("\n", lines) + "\n\n" + L.T("이대로 가져올까요?"),
            "Kubernetes", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    /// <summary>exec 인증 명령 확인 (MCP import_k8s_clusters 승인 창과 같은 내용). 계속하면 true</summary>
    private bool ConfirmExec(KubeconfigDoc doc, List<Row> execs)
    {
        var detail = execs.Select(r => McpK8sRules.AuthConfirmText(doc, r.Context.Name, r.ExecCommand, r.AuthProvider)).ToList();
        return Dialog.Show(this,
            McpK8sRules.AuthConfirmHeader(execs.Any(r => r.ExecCommand != null), execs.Any(r => r.AuthProvider != null)) +
            "\n\n" + L.T("실행될 exec 명령 (비밀로 보이는 환경 변수 값은 숨김):") + "\n" + string.Join("\n", detail) + "\n\n" + L.T("이대로 가져올까요?"),
            "Kubernetes", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    /// <summary>로컬 파일 참조 확인 (MCP import_k8s_clusters 승인 창과 같은 문구, KubeFileGuard). 계속하면 true</summary>
    private bool ConfirmFileRefs(List<KubeFileRef> refs) =>
        Dialog.Show(this, KubeFileGuard.ConfirmText(refs) + "\n\n" + L.T("이대로 가져올까요?"),
            "Kubernetes", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not TextBox) DragMove();
    }
}
