using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace MacDesk;

public record CategoryDef(string Id, string Name);

/// <summary>按应用类型自动归类，桌面分组和启动台共用。</summary>
internal static class Category
{
    public static readonly CategoryDef[] All =
    [
        new("mine", "我的作品"),
        new("web", "上网与社交"),
        new("work", "效率与笔记"),
        new("read", "阅读与写作"),
        new("dev", "开发与设计"),
        new("media", "影音与游戏"),
        new("system", "系统工具"),
        new("files", "文件"),
        new("other", "其他应用"),
    ];

    public static string NameOf(string id) => All.FirstOrDefault(c => c.Id == id)?.Name ?? id;

    // 从上往下匹配，先中先得。所以「微信开发者工具」要排在「微信」前面。
    static readonly (string id, string pattern)[] rules =
    [
        ("dev", @"开发者|visual studio|vs ?code|\bcode\.exe|devenv|matlab|simulink|carsim|kicad|blender|unreal|unity|android studio|pycharm|intellij|webstorm|clion|rider|goland|jetbrains|sublime|notepad\+\+|\bgit\b|github|docker|postman|insomnia|anaconda|jupyter|spyder|python|node\.?js|cursor|windsurf|\bide\b|arduino|altium|solidworks|autocad|fusion ?360|figma|sketch|photoshop|illustrator|affinity|premiere|after effects|lightroom|gimp|inkscape|krita|canva|pcb|schematic|gerber|inno setup|wireshark|putty|xshell|winscp|filezilla|mobaxterm|developer|sdk|ollama|codex|electron|debugg|gpuview|sample|wsl|ubuntu|terminal|powershell|command prompt|drawio|draw\.io|画图|\bpaint\b|creative cloud"),
        ("read", @"zotero|mendeley|endnote|reader|阅读|pdf|acrobat|foxit|福昕|kindle|calibre|epub|sumatra|okular|tex(studio|works|live| live|maker)?\b|dviout|latex|overleaf|\bword\b|winword|wps|libreoffice|sign\b|sign\.exe|词典|dictionary|eudic|欧路|deepl|translate|翻译|cnki|caj"),
        ("work", @"滴答|ticktick|todo|to do|things|obsidian|notion|flomo|evernote|印象笔记|onenote|logseq|typora|anki|eagle|mathpix|snip|截图|sticky|便笺|excel|powerpoint|\baccess\b|outlook|calendar|日历|mail\b|邮箱|thunderbird|飞书|feishu|lark|dingtalk|钉钉|teams|slack|zoom|腾讯会议|webex|power automate|copilot|chatgpt|claude|kimi|豆包|office|clipchamp|beeftext|xmind|幕布"),
        ("web", @"edge|chrome|firefox|safari|opera|brave|vivaldi|comet|浏览器|browser|wechat|weixin|微信|\bqq\b|\btim\b|telegram|whatsapp|discord|skype|signal|\bline\b|微博|小红书|网盘|netdisk|onedrive|dropbox|google drive|阿里云盘|迅雷|thunder|torrent|clash|v2ray|vpn|localsend|向日葵|todesk|anydesk|teamviewer|remote|远程|eagleget|天气|weather|资讯|\bnews\b"),
        ("media", @"steam|epic ?games|battle\.net|ubisoft|\borigin\b|\bgog\b|riot|wegame|rockstar|xbox|game|游戏|solitaire|minecraft|potplayer|vlc|mpv|player|播放|obs|spotify|music|音乐|网易云|cloudmusic|kugou|酷狗|kuwo|foobar|bilibili|哔哩|优酷|爱奇艺|腾讯视频|剪映|capcut|audacity|netflix|youtube|photos|照片|camera|media|clipchamp"),
        ("system", @"此电脑|this pc|my computer|回收站|recycle|控制面板|control panel|bandizip|7-?zip|winrar|\bzip\b|windirstat|everything|treesize|ccleaner|geek|uninstall|卸载|设置|settings|explorer|资源管理器|任务管理|task manager|registry|disk|driver|nvidia|\bmsi\b|nahimic|realtek|powertoys|cpu-z|gpu-z|hwinfo|aida64|calculator|计算器|notepad|记事本|clock|时钟|store|defender|security|services|system|character map|magnifier|narrator|keyboard|recorder|odbc|iscsi|event viewer|monitor|defrag|family|get started|print|scan|\bhp\b|thunderbolt|recovery|quick assist|run\b|安全中心|获取帮助|手机连接|phone link|backup|intel|英特尔"),
    ];

    static readonly Regex mineFolder = new(@"^(my\s*(own\s*)?(soft|app|project|tool|work|program)|我的(软件|编程|项目|作品|程序|应用|工具))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Lazy<string[]> identities = new(LoadIdentities);

    /// <summary>
    /// 怎么认出「自己做的软件」：版权信息里的作者是当前用户（Windows 用户名或 git 里配置的名字），
    /// 或者装在「My Softwares」「我的编程项目」这类文件夹里。
    /// </summary>
    static bool IsMine(string name, string target, string args, FileVersionInfo? v)
    {
        if (string.Equals(target, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(target).Equals("MacDesk.exe", StringComparison.OrdinalIgnoreCase)) return true;
        // 自己项目文件夹里附带的运行环境不算作品
        bool runtime = Regex.IsMatch(name, @"^(python|idle|electron|node\.?js|java|git)\b", RegexOptions.IgnoreCase);
        if (!runtime && (target + "\\" + args.Trim('"')).Split('\\', '/').Any(seg => mineFolder.IsMatch(seg))) return true;
        if (v == null) return false;
        string who = Letters(v.CompanyName) + "|" + Letters(v.LegalCopyright);
        return identities.Value.Any(who.Contains);
    }

    static string Letters(string? s) => new((s ?? "").Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    static string[] LoadIdentities()
    {
        var names = new List<string> { Letters(Environment.UserName) };
        try
        {
            string cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gitconfig");
            if (File.Exists(cfg))
            {
                var m = Regex.Match(File.ReadAllText(cfg), @"\[user\][^\[]*?^\s*name\s*=\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    names.Add(Letters(m.Groups[1].Value));
                    names.Add(Letters(string.Concat(m.Groups[1].Value.Split(' ').Reverse())));   // 名在前、姓在前都算
                }
            }
        }
        catch { }
        string[] generic = ["user", "admin", "administrator", "microsoft", "owner"];
        return names.Where(n => n.Length >= 4 && !generic.Contains(n)).Distinct().ToArray();
    }

    /// <param name="target">实际的 exe 路径，或商店应用的 AUMID</param>
    public static string Of(string name, string target, string args = "")
    {
        FileVersionInfo? v = null;
        try { if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target)) v = FileVersionInfo.GetVersionInfo(target); } catch { }
        if (IsMine(name, target, args, v)) return "mine";

        // 先看名字，认不出来再看 exe 名和版本信息（后者常有误导性的词）
        string file = target.Contains('\\') ? Path.GetFileName(target) : target;
        foreach (string text in new[] { name, file, v?.FileDescription ?? "" })
        {
            if (text.Length == 0) continue;
            foreach (var (id, pattern) in rules) if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase)) return id;
        }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (target.StartsWith(win, StringComparison.OrdinalIgnoreCase) || target.StartsWith("Microsoft.Windows", StringComparison.OrdinalIgnoreCase)) return "system";
        return "other";
    }
}
