using System.Globalization;

namespace OpenPerf.Installer;

internal enum InstallerLocale
{
    EnUs,
    ZhCn,
    JaJp
}

internal sealed class InstallerStrings
{
    public required string WindowTitle { get; init; }
    public required string HeaderSubtitle { get; init; }
    public required string VersionPrefix { get; init; }
    public required string LicenseNotice { get; init; }
    public required string InstallDirLabel { get; init; }
    public required string BrowseButton { get; init; }
    public required string DesktopShortcutLabel { get; init; }
    public required string StartMenuShortcutLabel { get; init; }
    public required string AutostartLabel { get; init; }
    public required string LaunchAfterInstallLabel { get; init; }
    public required string InstallButton { get; init; }
    public required string CancelButton { get; init; }
    public required string CloseButton { get; init; }
    public required string FinishButton { get; init; }
    public required string UninstallTitle { get; init; }
    public required string UninstallPrompt { get; init; }
    public required string PurgeUserDataLabel { get; init; }
    public required string UninstallButton { get; init; }
    public required string StepStoppingProcesses { get; init; }
    public required string StepExtracting { get; init; }
    public required string StepShortcuts { get; init; }
    public required string StepAutostart { get; init; }
    public required string StepRegistry { get; init; }
    public required string StepRemovingFiles { get; init; }
    public required string StepCleaningShortcuts { get; init; }
    public required string InstallSuccessTitle { get; init; }
    public required string InstallSuccessDetail { get; init; }
    public required string UninstallSuccessTitle { get; init; }
    public required string UninstallSuccessDetail { get; init; }
    public required string ErrorTitle { get; init; }
    public required string MissingPayloadMessage { get; init; }
    public required string InvalidDirectoryMessage { get; init; }
    public required string WindowsOnlyMessage { get; init; }
    public required string StartMenuUninstallName { get; init; }
    public required string ShortcutDescription { get; init; }
    public required string BrowseTitle { get; init; }

    public static InstallerLocale ResolveLocale(string? overrideCode)
    {
        if (!string.IsNullOrWhiteSpace(overrideCode))
        {
            if (overrideCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return InstallerLocale.ZhCn;
            if (overrideCode.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                return InstallerLocale.JaJp;
            if (overrideCode.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                return InstallerLocale.EnUs;
        }

        string ui = CultureInfo.CurrentUICulture.Name;
        if (ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return InstallerLocale.ZhCn;
        if (ui.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return InstallerLocale.JaJp;
        return InstallerLocale.EnUs;
    }

    public static InstallerStrings For(InstallerLocale locale) => locale switch
    {
        InstallerLocale.ZhCn => new()
        {
            WindowTitle = "OpenPerf 安装程序",
            HeaderSubtitle = "开源性能、帧率 OSD 悬浮窗与硬件能耗监控套件",
            VersionPrefix = "版本",
            LicenseNotice = "本软件依据 GNU AGPL v3.0 开源许可证发布，您可在安装后通过设置查看完整条款。",
            InstallDirLabel = "安装位置",
            BrowseButton = "浏览...",
            DesktopShortcutLabel = "创建桌面快捷方式",
            StartMenuShortcutLabel = "创建「开始」菜单快捷方式",
            AutostartLabel = "开机自动启动后台监控（通过计划任务静默提权，无 UAC 弹窗）",
            LaunchAfterInstallLabel = "安装完成后立即启动 OpenPerf",
            InstallButton = "立即安装",
            CancelButton = "取消",
            CloseButton = "关闭",
            FinishButton = "完成",
            UninstallTitle = "卸载 OpenPerf",
            UninstallPrompt = "即将从您的电脑中移除 OpenPerf 应用程序、快捷方式及后台开机启动项。",
            PurgeUserDataLabel = "同时删除本地配置、游戏规则与历史性能报告 (%LOCALAPPDATA%\\OpenPerf)",
            UninstallButton = "确认卸载",
            StepStoppingProcesses = "正在安全停止运行中的 OpenPerf 进程...",
            StepExtracting = "正在解压并安装程序文件...",
            StepShortcuts = "正在创建系统快捷方式...",
            StepAutostart = "正在配置 Windows 开机自启任务...",
            StepRegistry = "正在写入系统安装信息与卸载入口...",
            StepRemovingFiles = "正在移除程序文件...",
            StepCleaningShortcuts = "正在清理快捷方式、开机任务与注册表...",
            InstallSuccessTitle = "OpenPerf 安装完成",
            InstallSuccessDetail = "已安装至选定目录。您可以通过界面控制中心或系统托盘随时管理硬件概览、游戏内 OSD 与性能报告。",
            UninstallSuccessTitle = "OpenPerf 已卸载",
            UninstallSuccessDetail = "OpenPerf 已从您的系统中移除。",
            ErrorTitle = "安装出错",
            MissingPayloadMessage = "安装器缺少内嵌安装包。请使用 scripts/package-windows.ps1 构建完整的发布安装器。",
            InvalidDirectoryMessage = "请选择有效的本地安装目录。",
            WindowsOnlyMessage = "OpenPerf 安装程序当前仅支持 Windows 10 / 11 x64。",
            StartMenuUninstallName = "卸载 OpenPerf",
            ShortcutDescription = "OpenPerf 性能、硬件遥测与能耗监控",
            BrowseTitle = "选择 OpenPerf 安装文件夹"
        },
        InstallerLocale.JaJp => new()
        {
            WindowTitle = "OpenPerf セットアップ",
            HeaderSubtitle = "オープンソース性能・フレームペース OSD・電力モニター",
            VersionPrefix = "バージョン",
            LicenseNotice = "このソフトウェアは GNU AGPL v3.0 ライセンスで提供されています。",
            InstallDirLabel = "インストール先フォルダ",
            BrowseButton = "参照...",
            DesktopShortcutLabel = "デスクトップにショートカットを作成",
            StartMenuShortcutLabel = "スタートメニューにショートカットを作成",
            AutostartLabel = "Windows 起動時にバックグラウンド監視を自動開始（タスクスケジューラ）",
            LaunchAfterInstallLabel = "インストール完了後に OpenPerf を起動する",
            InstallButton = "インストール",
            CancelButton = "キャンセル",
            CloseButton = "閉じる",
            FinishButton = "完了",
            UninstallTitle = "OpenPerf のアンインストール",
            UninstallPrompt = "OpenPerf アプリケーション、ショートカット、および自動起動タスクを削除します。",
            PurgeUserDataLabel = "ローカル設定と保存済みパフォーマンスレポートも削除する (%LOCALAPPDATA%\\OpenPerf)",
            UninstallButton = "アンインストール",
            StepStoppingProcesses = "実行中の OpenPerf プロセスを安全に停止しています...",
            StepExtracting = "アプリケーションファイルを展開しています...",
            StepShortcuts = "ショートカットを作成しています...",
            StepAutostart = "Windows ログオン自動起動を設定しています...",
            StepRegistry = "アンインストール情報を登録しています...",
            StepRemovingFiles = "アプリケーションファイルを削除しています...",
            StepCleaningShortcuts = "ショートカット・タスク・レジストリを整理しています...",
            InstallSuccessTitle = "OpenPerf のインストールが完了しました",
            InstallSuccessDetail = "選択したフォルダにインストールされました。タスクトレイとコントロールセンターから監視機能をご利用いただけます。",
            UninstallSuccessTitle = "OpenPerf をアンインストールしました",
            UninstallSuccessDetail = "OpenPerf はこの PC から削除されました。",
            ErrorTitle = "セットアップ エラー",
            MissingPayloadMessage = "内蔵のパッケージデータが見つかりません。scripts/package-windows.ps1 でインストーラーをビルドしてください。",
            InvalidDirectoryMessage = "有効なインストール先パスを指定してください。",
            WindowsOnlyMessage = "OpenPerf セットアップは現在 Windows 10 / 11 x64 のみをサポートしています。",
            StartMenuUninstallName = "OpenPerf をアンインストール",
            ShortcutDescription = "OpenPerf 性能・電力モニター",
            BrowseTitle = "OpenPerf のインストール先を選択"
        },
        _ => new()
        {
            WindowTitle = "OpenPerf Setup",
            HeaderSubtitle = "Open-Source Performance, Direct2D OSD & Energy Monitor",
            VersionPrefix = "Version",
            LicenseNotice = "Licensed under GNU AGPL v3.0 (AGPL-3.0-only). Full terms are included in Settings -> About.",
            InstallDirLabel = "Install Location",
            BrowseButton = "Browse...",
            DesktopShortcutLabel = "Create a Desktop shortcut",
            StartMenuShortcutLabel = "Create Start Menu shortcuts",
            AutostartLabel = "Start background monitor automatically at Windows logon (no UAC prompt)",
            LaunchAfterInstallLabel = "Launch OpenPerf when setup finishes",
            InstallButton = "Install",
            CancelButton = "Cancel",
            CloseButton = "Close",
            FinishButton = "Finish",
            UninstallTitle = "Uninstall OpenPerf",
            UninstallPrompt = "This will remove OpenPerf binaries, shortcuts, and scheduled logon autostart from your PC.",
            PurgeUserDataLabel = "Also delete local settings, rules & saved reports (%LOCALAPPDATA%\\OpenPerf)",
            UninstallButton = "Uninstall",
            StepStoppingProcesses = "Stopping running OpenPerf processes gracefully...",
            StepExtracting = "Extracting OpenPerf application files...",
            StepShortcuts = "Creating Windows shortcuts...",
            StepAutostart = "Configuring Windows logon autostart task...",
            StepRegistry = "Registering Add/Remove Programs uninstaller...",
            StepRemovingFiles = "Removing installed files...",
            StepCleaningShortcuts = "Cleaning up shortcuts, scheduled task, and registry...",
            InstallSuccessTitle = "OpenPerf Installed Successfully",
            InstallSuccessDetail = "Setup is complete. Manage hardware telemetry, Direct2D OSD, and performance reports from OpenPerf UI or the tray icon.",
            UninstallSuccessTitle = "OpenPerf Uninstalled",
            UninstallSuccessDetail = "OpenPerf has been removed from your system.",
            ErrorTitle = "Setup Error",
            MissingPayloadMessage = "The embedded installer payload was not found. Package the installer using scripts/package-windows.ps1.",
            InvalidDirectoryMessage = "Please choose a valid local installation folder.",
            WindowsOnlyMessage = "OpenPerf Setup currently supports Windows 10 / 11 x64 only.",
            StartMenuUninstallName = "Uninstall OpenPerf",
            ShortcutDescription = "OpenPerf Real-Time Performance & Energy Monitor",
            BrowseTitle = "Choose OpenPerf Installation Folder"
        }
    };
}
