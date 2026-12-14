using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace PersonalTunnel;

public partial class RoutingRulesView : UserControl
{
    const int PageSize = 100;
    sealed record Source(string Id, string Label);
    sealed record Row(int Number, string Text);
    sealed record Page(List<Row> Rows, int Total, int Matches);
    string mode = "ikerRule";
    string[]? appliedRules;
    int page;
    bool opening;
    CancellationTokenSource? pending;

    public RoutingRulesView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) pending?.Cancel(); else Refresh(); };
    }

    public void Open(string routingMode, string[]? appliedIkerRules = null)
    {
        mode = routingMode;
        appliedRules = appliedIkerRules;
        var displayMode = mode switch { "rules" => "规则", "global" => "全局代理", "direct" => "直连", _ => "ikerRule" };
        ModeSummary.Text = appliedRules is null ? $"下次连接使用 · {displayMode}" : $"当前连接使用 · {displayMode}";
        opening = true;
        try
        {
            var sources = new List<Source> { new("rules", "策略匹配顺序"), new("ikerConfig", "ikerRule 共享配置"),
                new("overrides", "本机例外原文"), new("deliveryCache", "微软更新缓存（本机）"),
                new("adaptiveDirect", "已验证直连（本机）") };
            if (mode != "rules") sources.Add(new("loyalRules", "开源白名单匹配顺序（预览）"));
            sources.AddRange(RoutingRules.SourceFiles.Select(file => new Source(file,
                mode == "rules" ? file : $"{file}（预览）")));
            Sources.ItemsSource = sources;
            Sources.SelectedIndex = 0;
            SearchBox.Clear();
            page = 0;
        }
        finally { opening = false; }
        Refresh();
    }

    void SourceChanged(object sender, SelectionChangedEventArgs e) { page = 0; Refresh(); }
    void SearchChanged(object sender, TextChangedEventArgs e) { page = 0; Refresh(debounce: true); }
    void PreviousClick(object sender, RoutedEventArgs e) { if (page > 0) { page--; Refresh(); } }
    void NextClick(object sender, RoutedEventArgs e) { page++; Refresh(); }

    async void Refresh(bool debounce = false)
    {
        if (opening || Sources?.SelectedItem is not Source source) return;
        pending?.Cancel();
        using var read = new CancellationTokenSource();
        pending = read;
        var token = read.Token;
        var selectedMode = mode;
        var loaded = appliedRules;
        var query = SearchBox.Text.Trim();
        int index = page;
        SourceNote.Text = source.Id switch
        {
            "rules" => "按行号从上到下匹配，首条命中的规则决定流向。",
            "ikerConfig" => "ikerRule.yaml · 本机已保存的共享配置，连接时读取。",
            "overrides" => "routing-overrides.txt · 磁盘原文。重新加载规则或下次连接使用 ikerRule 时生效。",
            "adaptiveDirect" => "按程序和目标验证的临时直连规则。直连拨号失败或到期后撤销。",
            "deliveryCache" => "Windows 传递优化发现的缓存地址，仅用于 ikerRule 的更新下载直连。",
            "loyalRules" => "Loyalsoldier 白名单 · 仅供查看，切换至「规则」策略后生效。",
            _ => mode == "rules" ? $"Loyalsoldier · {source.Id}" : $"Loyalsoldier · {source.Id} · 仅供查看"
        };
        Previous.IsEnabled = Next.IsEnabled = false;
        Lines.ItemsSource = null;
        Counts.Text = "";
        Empty.Text = "正在读取规则…";
        try
        {
            if (debounce) await Task.Delay(180, token);
            var result = await Task.Run(() => ReadPage(RoutingRules.ReadForDisplay(selectedMode, source.Id, loaded),
                query, index, token), token);
            token.ThrowIfCancellationRequested();
            int pages = Math.Max(1, (int)Math.Ceiling(result.Matches / (double)PageSize));
            if (index >= pages) { page = pages - 1; Refresh(); return; }
            Lines.ItemsSource = result.Rows;
            Empty.Text = result.Rows.Count > 0 ? "" : result.Total == 0 ? "当前来源没有规则行" : "未找到匹配行";
            string size = query.Length == 0 ? $"共 {result.Total:N0} 行" : $"匹配 {result.Matches:N0} / {result.Total:N0} 行";
            Counts.Text = $"{size}  ·  第 {index + 1:N0} / {pages:N0} 页";
            Previous.IsEnabled = index > 0;
            Next.IsEnabled = index + 1 < pages;
            if (result.Rows.Count > 0) Lines.ScrollIntoView(result.Rows[0]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TunnelException)
        {
            if (!token.IsCancellationRequested) Empty.Text = ex is TunnelException ? ex.Message : "无法读取所选规则文件。";
        }
        finally { if (pending == read) pending = null; }
    }

    static Page ReadPage(IEnumerable<string> lines, string query, int index, CancellationToken token)
    {
        var rows = new List<Row>(PageSize);
        int total = 0, matches = 0;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            total++;
            if (!line.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (matches++ / PageSize == index) rows.Add(new(total, line));
        }
        return new(rows, total, matches);
    }
}
