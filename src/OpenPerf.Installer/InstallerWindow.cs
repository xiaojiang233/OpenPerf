using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OpenPerf.Installer;

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class InstallerWindow
{
    private enum Stage
    {
        Options,
        UninstallConfirm,
        Working,
        Succeeded,
        Failed
    }

    private enum HitId
    {
        None = 0,
        Browse = 1,
        ChkDesktop = 2,
        ChkStartMenu = 3,
        ChkAutostart = 4,
        ChkLaunch = 5,
        ChkPurgeData = 6,
        Primary = 7,
        Secondary = 8
    }

    private struct HitRect(HitId id, int left, int top, int right, int bottom)
    {
        public HitId Id = id;
        public int Left = left;
        public int Top = top;
        public int Right = right;
        public int Bottom = bottom;

        public readonly bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    }

    // BGR COLORREF helpers (OpenPerf Dark Theme: #161618, #1E1E22, #25252B, #3B82F6, #F0F1F5)
    private const uint ColorCanvas = 0x00181616;
    private const uint ColorCard = 0x00221E1E;
    private const uint ColorElevated = 0x002B2525;
    private const uint ColorHover = 0x00393131;
    private const uint ColorBorder = 0x00342C2C;
    private const uint ColorBorderAccent = 0x00605040;
    private const uint ColorTextPrimary = 0x00F5F1F0;
    private const uint ColorTextSecondary = 0x00B0A19C;
    private const uint ColorTextMuted = 0x0082726C;
    private const uint ColorAccent = 0x00F6823B;
    private const uint ColorAccentHover = 0x00EB6325;
    private const uint ColorDanger = 0x004444EF;
    private const uint ColorDangerHover = 0x002626DC;
    private const uint ColorSuccess = 0x0081B910;
    private const uint ColorWhite = 0x00FFFFFF;

    private const uint WmDestroy = 0x0002;
    private const uint WmSize = 0x0005;
    private const uint WmClose = 0x0010;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmPaint = 0x000F;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmSetFont = 0x0030;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseLeave = 0x02A3;
    private const uint WmCtlColorEdit = 0x0133;
    private const uint WmKeyDown = 0x0100;
    private const uint WmTimer = 0x0113;
    private const nuint WorkerTimer = 1;

    private const uint WsOverlapped = 0x00000000;
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsMinimizeBox = 0x00020000;
    private const uint WsVisible = 0x10000000;
    private const uint WsChild = 0x40000000;
    private const uint WsTabStop = 0x00010000;
    private const uint EsAutoHScroll = 0x0080;

    private const int GwlpUserData = -21;
    private const int BaseWidth = 600;
    private const int BaseHeight = 456;

    private readonly InstallOptions _options;
    private readonly InstallerStrings _strings;
    private readonly List<HitRect> _hits = new(12);
    private readonly object _stateLock = new();

    private Stage _stage;
    private int _progressPercent;
    private string _progressMessage = string.Empty;
    private string _errorMessage = string.Empty;
    private HitId _hoverId;
    private HitId _pressedId;
    private bool _trackingMouse;
    private bool? _workerSucceeded;
    private Thread? _worker;

    private nint _hwnd;
    private nint _editHwnd;
    private nint _editBrush;
    private nint _largeIcon;
    private nint _smallIcon;
    private bool _ownsIcons;
    private nint _fontTitle;
    private nint _fontSubtitle;
    private nint _fontBody;
    private nint _fontBodyBold;
    private nint _fontSmall;
    private uint _dpi = 96;
    private int _clientW;
    private int _clientH;

    private GCHandle _selfHandle;

    public InstallerWindow(InstallOptions options, InstallerStrings strings, bool startInUninstallMode)
    {
        _options = options;
        _strings = strings;
        _stage = startInUninstallMode ? Stage.UninstallConfirm : Stage.Options;
    }

    public int RunModal()
    {
        nint hInstance = GetModuleHandleW(0);
        string className = $"OpenPerfSetupWnd_{Environment.ProcessId}";
        _selfHandle = GCHandle.Alloc(this);
        ushort atom = 0;

        try
        {
            LoadAppIcons();
            _editBrush = CreateSolidBrush(ColorElevated);
            fixed (char* pClass = className)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    Style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                    LpfnWndProc = &WndProc,
                    HInstance = hInstance,
                    HIcon = _largeIcon,
                    HIconSm = _smallIcon,
                    HCursor = LoadCursorW(0, 32512), // IDC_ARROW
                    LpszClassName = pClass
                };
                atom = RegisterClassExW(in wc);
            }

            if (atom == 0)
                return 1;

            int initW = MulDiv(BaseWidth, 96, 96);
            int initH = MulDiv(BaseHeight, 96, 96);
            var rc = new Rect { Right = initW, Bottom = initH };
            _ = AdjustWindowRectEx(ref rc, WsOverlapped | WsCaption | WsSysMenu | WsMinimizeBox, 0, 0);

            string title = _stage == Stage.UninstallConfirm ? _strings.UninstallTitle : _strings.WindowTitle;
            _hwnd = CreateWindowExW(
                0,
                className,
                title,
                WsOverlapped | WsCaption | WsSysMenu | WsMinimizeBox,
                0, 0,
                rc.Right - rc.Left,
                rc.Bottom - rc.Top,
                0, 0, hInstance, 0);

            if (_hwnd == 0)
                return 1;

            SetWindowLongPtrW(_hwnd, GwlpUserData, GCHandle.ToIntPtr(_selfHandle));

            _dpi = GetDpiForWindow(_hwnd);
            if (_dpi == 0)
                _dpi = 96;

            RecreateFonts();
            ResizeAndCenterWindow(_dpi);
            ApplyDarkTitleBar(_hwnd);
            CreatePathEditControl(hInstance);
            SyncControlsVisibility();

            _ = ShowWindow(_hwnd, 5); // SW_SHOW
            _ = UpdateWindow(_hwnd);

            int result;
            while ((result = GetMessageW(out Msg msg, 0, 0, 0)) > 0)
            {
                _ = TranslateMessage(in msg);
                _ = DispatchMessageW(in msg);
            }

            return result < 0 || _stage == Stage.Failed ? 1 : _stage == Stage.Succeeded ? 0 : 3;
        }
        finally
        {
            _worker?.Join();
            if (_hwnd != 0)
                _ = DestroyWindow(_hwnd);
            if (atom != 0)
                _ = UnregisterClassW(className, hInstance);
            CleanupGdiResources();
            if (_ownsIcons)
            {
                if (_smallIcon != 0 && _smallIcon != _largeIcon)
                    _ = DestroyIcon(_smallIcon);
                if (_largeIcon != 0)
                    _ = DestroyIcon(_largeIcon);
            }
            if (_selfHandle.IsAllocated) _selfHandle.Free();
        }
    }

    private void LoadAppIcons()
    {
        using Stream? icoStream = InstallEngine.OpenEmbeddedIcon();
        if (icoStream is not null)
        {
            using var ms = new MemoryStream();
            icoStream.CopyTo(ms);
            byte[] data = ms.ToArray();
            _largeIcon = CreateIconFromIcoBytes(data, 48);
            _smallIcon = CreateIconFromIcoBytes(data, 16);
            if (_largeIcon != 0 || _smallIcon != 0)
            {
                _ownsIcons = true;
                if (_largeIcon == 0)
                    _largeIcon = _smallIcon;
                if (_smallIcon == 0)
                    _smallIcon = _largeIcon;
                return;
            }
        }

        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
        {
            nint large = 0;
            nint small = 0;
            if (ExtractIconExW(exe, 0, &large, &small, 1) != uint.MaxValue && (large != 0 || small != 0))
            {
                _ownsIcons = true;
                _largeIcon = large != 0 ? large : small;
                _smallIcon = small != 0 ? small : large;
                return;
            }
        }

        _largeIcon = LoadIconW(0, 32512);
        _smallIcon = _largeIcon;
    }

    private static nint CreateIconFromIcoBytes(byte[] data, int targetSize)
    {
        if (data.Length < 6 || data[0] != 0 || data[1] != 0 || data[2] != 1 || data[3] != 0)
            return 0;

        int count = data[4] | (data[5] << 8);
        int endOfDirectory = 6 + count * 16;
        if (endOfDirectory > data.Length)
            return 0;

        int bestOffset = -1;
        int bestSize = 0;
        int bestScore = int.MaxValue;

        for (int i = 0; i < count; i++)
        {
            int entryPos = 6 + (i * 16);
            int w = data[entryPos] == 0 ? 256 : data[entryPos];
            int bytesInRes = BitConverter.ToInt32(data, entryPos + 8);
            int imageOffset = BitConverter.ToInt32(data, entryPos + 12);
            if (bytesInRes <= 0 || imageOffset < endOfDirectory || imageOffset > data.Length - bytesInRes)
                continue;

            int score = w >= targetSize ? (w - targetSize) : (1000 + (targetSize - w));
            if (score < bestScore)
            {
                bestScore = score;
                bestOffset = imageOffset;
                bestSize = bytesInRes;
            }
        }

        if (bestOffset < 0)
            return 0;

        fixed (byte* ptr = &data[bestOffset])
            return CreateIconFromResourceEx(ptr, (uint)bestSize, 1, 0x00030000, targetSize, targetSize, 0);
    }

    private int S(int px) => MulDiv(px, (int)_dpi, 96);

    private void RecreateFonts()
    {
        DeleteObjectIfSet(ref _fontTitle);
        DeleteObjectIfSet(ref _fontSubtitle);
        DeleteObjectIfSet(ref _fontBody);
        DeleteObjectIfSet(ref _fontBodyBold);
        DeleteObjectIfSet(ref _fontSmall);

        string face = _strings.WindowTitle.Any(static c => c > 0x3000) ? "Microsoft YaHei UI" : "Segoe UI";
        _fontTitle = MakeFont(face, S(21), 700);
        _fontSubtitle = MakeFont(face, S(13), 400);
        _fontBody = MakeFont(face, S(14), 400);
        _fontBodyBold = MakeFont(face, S(14), 600);
        _fontSmall = MakeFont(face, S(12), 400);

        if (_editHwnd != 0)
            _ = SendMessageW(_editHwnd, WmSetFont, _fontBody, 1);
    }

    private static nint MakeFont(string face, int heightPx, int weight)
    {
        fixed (char* pFace = face)
        {
            return CreateFontW(
                -heightPx, 0, 0, 0, weight,
                0, 0, 0, 1, 0, 0, 5, 0, pFace);
        }
    }

    private void CreatePathEditControl(nint hInstance)
    {
        _editHwnd = CreateWindowExW(
            0, "EDIT", _options.InstallDir,
            WsChild | WsVisible | WsTabStop | EsAutoHScroll,
            0, 0, 100, 24,
            _hwnd, 101, hInstance, 0);
        if (_editHwnd != 0)
            _ = SendMessageW(_editHwnd, WmSetFont, _fontBody, 1);
    }

    private void SyncControlsVisibility()
    {
        if (_editHwnd != 0)
            _ = ShowWindow(_editHwnd, _stage == Stage.Options ? 5 : 0);

        LayoutAndRepaint();
    }

    private void ResizeAndCenterWindow(uint dpi)
    {
        uint style = WsOverlapped | WsCaption | WsSysMenu | WsMinimizeBox;
        int w = MulDiv(BaseWidth, (int)dpi, 96);
        int h = MulDiv(BaseHeight, (int)dpi, 96);
        var rc = new Rect { Right = w, Bottom = h };
        _ = AdjustWindowRectExForDpi(ref rc, style, 0, 0, dpi);

        int outerW = rc.Right - rc.Left;
        int outerH = rc.Bottom - rc.Top;

        int x = 100;
        int y = 100;
        nint monitor = MonitorFromWindow(_hwnd, 2); // MONITOR_DEFAULTTONEAREST
        var mi = new MonitorInfo { CbSize = (uint)sizeof(MonitorInfo) };
        if (monitor != 0 && GetMonitorInfoW(monitor, ref mi) != 0)
        {
            x = mi.RcWork.Left + ((mi.RcWork.Right - mi.RcWork.Left - outerW) / 2);
            y = mi.RcWork.Top + ((mi.RcWork.Bottom - mi.RcWork.Top - outerH) / 2);
        }

        _ = SetWindowPos(_hwnd, 0, x, y, outerW, outerH, 0x0004 | 0x0010); // SWP_NOZORDER | SWP_NOACTIVATE
    }

    private static void ApplyDarkTitleBar(nint hwnd)
    {
        int one = 1;
        _ = DwmSetWindowAttribute(hwnd, 20, &one, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        uint captionColor = ColorCanvas;
        _ = DwmSetWindowAttribute(hwnd, 35, &captionColor, sizeof(uint)); // DWMWA_CAPTION_COLOR (Win11)
        uint borderColor = ColorBorder;
        _ = DwmSetWindowAttribute(hwnd, 34, &borderColor, sizeof(uint)); // DWMWA_BORDER_COLOR
    }

    private void LayoutAndRepaint()
    {
        if (_hwnd == 0)
            return;

        _ = GetClientRect(_hwnd, out Rect cr);
        _clientW = Math.Max(1, cr.Right - cr.Left);
        _clientH = Math.Max(1, cr.Bottom - cr.Top);
        RebuildLayoutGeometry();
        _ = InvalidateRect(_hwnd, 0, 0);
    }

    private void RebuildLayoutGeometry()
    {
        _hits.Clear();
        int pad = S(24);
        int footerH = S(64);
        int btnW = S(124);
        int btnH = S(36);
        int gap = S(12);
        int btnY = _clientH - pad - btnH + S(8);

        if (_stage is Stage.Options or Stage.UninstallConfirm)
        {
            _hits.Add(new(HitId.Primary, _clientW - pad - btnW, btnY, _clientW - pad, btnY + btnH));
            _hits.Add(new(HitId.Secondary, _clientW - pad - (btnW * 2) - gap, btnY, _clientW - pad - btnW - gap, btnY + btnH));
        }
        else if (_stage is Stage.Succeeded or Stage.Failed)
        {
            _hits.Add(new(HitId.Primary, _clientW - pad - btnW, btnY, _clientW - pad, btnY + btnH));
        }

        int cardLeft = pad;
        int cardRight = _clientW - pad;
        int contentTop = S(92);

        if (_stage == Stage.Options)
        {
            int editTop = contentTop + S(48);
            int browseW = S(92);
            int editH = S(34);
            int browseLeft = cardRight - S(16) - browseW;
            int editLeft = cardLeft + S(16);
            int editW = Math.Max(100, browseLeft - editLeft - S(10));

            if (_editHwnd != 0)
                _ = MoveWindow(_editHwnd, editLeft + S(10), editTop + S(7), editW - S(20), editH - S(12), 1);

            _hits.Add(new(HitId.Browse, browseLeft, editTop, browseLeft + browseW, editTop + editH));

            int chkLeft = cardLeft + S(16);
            int chkRight = cardRight - S(16);
            int chkTop = editTop + editH + S(22);
            int rowH = S(32);

            _hits.Add(new(HitId.ChkDesktop, chkLeft, chkTop, chkRight, chkTop + rowH));
            _hits.Add(new(HitId.ChkStartMenu, chkLeft, chkTop + rowH, chkRight, chkTop + (rowH * 2)));
            _hits.Add(new(HitId.ChkAutostart, chkLeft, chkTop + (rowH * 2), chkRight, chkTop + (rowH * 3)));
            _hits.Add(new(HitId.ChkLaunch, chkLeft, chkTop + (rowH * 3), chkRight, chkTop + (rowH * 4)));
        }
        else if (_stage == Stage.UninstallConfirm)
        {
            int chkLeft = cardLeft + S(18);
            int chkRight = cardRight - S(18);
            int chkTop = contentTop + S(116);
            _hits.Add(new(HitId.ChkPurgeData, chkLeft, chkTop, chkRight, chkTop + S(36)));
        }
        else if (_stage == Stage.Succeeded && !_options.Uninstall)
        {
            int chkLeft = cardLeft + S(20);
            int chkRight = cardRight - S(20);
            int chkTop = contentTop + S(160);
            _hits.Add(new(HitId.ChkLaunch, chkLeft, chkTop, chkRight, chkTop + S(34)));
        }
        else
        {
            _ = footerH;
        }
    }

    private void OnPaint(nint hwnd)
    {
        var ps = default(PaintStruct);
        nint hdc = BeginPaint(hwnd, out ps);
        if (hdc == 0)
            return;

        nint memDc = 0;
        nint memBmp = 0;
        nint oldBmp = 0;
        try
        {
            if (_clientW <= 0 || _clientH <= 0)
                return;
            memDc = CreateCompatibleDC(hdc);
            if (memDc != 0)
            {
                memBmp = CreateCompatibleBitmap(hdc, _clientW, _clientH);
                if (memBmp != 0)
                    oldBmp = SelectObject(memDc, memBmp);
            }

            if (oldBmp == 0 || oldBmp == -1)
                DrawScene(hdc);
            else
            {
                DrawScene(memDc);
                _ = BitBlt(hdc, 0, 0, _clientW, _clientH, memDc, 0, 0, 0x00CC0020); // SRCCOPY
            }
        }
        finally
        {
            if (oldBmp != 0 && oldBmp != -1)
                _ = SelectObject(memDc, oldBmp);
            if (memBmp != 0)
                _ = DeleteObject(memBmp);
            if (memDc != 0)
                _ = DeleteDC(memDc);
            _ = EndPaint(hwnd, in ps);
        }
    }

    private void DrawScene(nint dc)
    {
        SetBkMode(dc, 1); // TRANSPARENT
        FillSolidRect(dc, 0, 0, _clientW, _clientH, ColorCanvas);

        int pad = S(24);
        int iconSize = S(40);
        int headerTop = S(22);

        if (_largeIcon != 0)
            _ = DrawIconEx(dc, pad, headerTop, _largeIcon, iconSize, iconSize, 0, 0, 0x0003);

        int titleLeft = pad + iconSize + S(14);
        string title = _stage == Stage.UninstallConfirm || (_options.Uninstall && _stage != Stage.Options)
            ? _strings.UninstallTitle
            : _strings.WindowTitle;
        DrawSingleLineText(dc, title, _fontTitle, ColorTextPrimary, titleLeft, headerTop - S(2), _clientW - pad);

        string subtitle = $"{_strings.HeaderSubtitle}  ·  {_strings.VersionPrefix} v{InstallEngine.AppVersion}";
        DrawSingleLineText(dc, subtitle, _fontSubtitle, ColorTextSecondary, titleLeft, headerTop + S(26), _clientW - pad);

        // Subtle separator
        FillSolidRect(dc, pad, S(78), _clientW - pad, S(79), ColorBorder);

        // Main content card
        int cardTop = S(92);
        int cardBottom = _clientH - S(78);
        DrawRoundedPanel(dc, pad, cardTop, _clientW - pad, cardBottom, S(10), ColorCard, ColorBorder);

        switch (_stage)
        {
            case Stage.Options:
                DrawOptionsCard(dc, pad, cardTop);
                DrawActionButton(dc, HitId.Secondary, _strings.CancelButton, primary: false, danger: false);
                DrawActionButton(dc, HitId.Primary, _strings.InstallButton, primary: true, danger: false);
                break;

            case Stage.UninstallConfirm:
                DrawUninstallConfirmCard(dc, pad, cardTop, _clientW - pad);
                DrawActionButton(dc, HitId.Secondary, _strings.CancelButton, primary: false, danger: false);
                DrawActionButton(dc, HitId.Primary, _strings.UninstallButton, primary: true, danger: true);
                break;

            case Stage.Working:
                DrawWorkingCard(dc, pad, cardTop, _clientW - pad);
                break;

            case Stage.Succeeded:
                DrawResultCard(dc, pad, cardTop, _clientW - pad, success: true);
                DrawActionButton(dc, HitId.Primary, _strings.FinishButton, primary: true, danger: false);
                break;

            case Stage.Failed:
                DrawResultCard(dc, pad, cardTop, _clientW - pad, success: false);
                DrawActionButton(dc, HitId.Primary, _strings.CloseButton, primary: true, danger: false);
                break;
        }
    }

    private void DrawOptionsCard(nint dc, int cardLeft, int cardTop)
    {
        int innerLeft = cardLeft + S(16);
        int innerRight = _clientW - cardLeft - S(16);

        DrawSingleLineText(dc, _strings.InstallDirLabel, _fontBodyBold, ColorTextPrimary, innerLeft, cardTop + S(16), innerRight);

        // Edit box outer container frame
        int editTop = cardTop + S(48);
        int browseW = S(92);
        int editH = S(34);
        int browseLeft = innerRight - browseW;
        int editRight = browseLeft - S(10);
        DrawRoundedPanel(dc, innerLeft, editTop, editRight, editTop + editH, S(6), ColorElevated, ColorBorderAccent);

        DrawSecondaryButtonRect(dc, HitId.Browse, _strings.BrowseButton);

        DrawCheckbox(dc, HitId.ChkDesktop, _options.CreateDesktopShortcut, _strings.DesktopShortcutLabel);
        DrawCheckbox(dc, HitId.ChkStartMenu, _options.CreateStartMenuShortcuts, _strings.StartMenuShortcutLabel);
        DrawCheckbox(dc, HitId.ChkAutostart, _options.EnableAutostart, _strings.AutostartLabel);
        DrawCheckbox(dc, HitId.ChkLaunch, _options.LaunchAfterInstall, _strings.LaunchAfterInstallLabel);

        int licenseTop = cardTop + S(240);
        DrawWrappedText(dc, _strings.LicenseNotice, _fontSmall, ColorTextMuted, innerLeft, licenseTop, innerRight, licenseTop + S(40));
    }

    private void DrawUninstallConfirmCard(nint dc, int cardLeft, int cardTop, int cardRight)
    {
        int innerLeft = cardLeft + S(18);
        int innerRight = cardRight - S(18);

        DrawSingleLineText(dc, _strings.UninstallTitle, _fontBodyBold, ColorTextPrimary, innerLeft, cardTop + S(22), innerRight);
        DrawWrappedText(dc, _strings.UninstallPrompt, _fontBody, ColorTextSecondary, innerLeft, cardTop + S(52), innerRight, cardTop + S(104));
        DrawCheckbox(dc, HitId.ChkPurgeData, _options.PurgeUserDataOnUninstall, _strings.PurgeUserDataLabel);
    }

    private void DrawWorkingCard(nint dc, int cardLeft, int cardTop, int cardRight)
    {
        int pct;
        string msg;
        lock (_stateLock)
        {
            pct = Math.Clamp(_progressPercent, 0, 100);
            msg = _progressMessage;
        }

        int innerLeft = cardLeft + S(22);
        int innerRight = cardRight - S(22);

        DrawSingleLineText(dc, msg, _fontBodyBold, ColorTextPrimary, innerLeft, cardTop + S(64), innerRight - S(60));
        string pctText = $"{pct}%";
        DrawRightAlignedText(dc, pctText, _fontBodyBold, ColorAccent, innerRight - S(60), cardTop + S(64), innerRight);

        int barTop = cardTop + S(100);
        int barH = S(14);
        DrawRoundedPanel(dc, innerLeft, barTop, innerRight, barTop + barH, S(7), ColorElevated, ColorBorder);

        int fillW = (int)Math.Round((innerRight - innerLeft - S(2)) * (pct / 100.0));
        if (fillW > S(8))
            DrawRoundedPanel(dc, innerLeft + S(1), barTop + S(1), innerLeft + S(1) + fillW, barTop + barH - S(1), S(6), ColorAccent, ColorAccent);
    }

    private void DrawResultCard(nint dc, int cardLeft, int cardTop, int cardRight, bool success)
    {
        int innerLeft = cardLeft + S(20);
        int innerRight = cardRight - S(20);
        uint badgeColor = success ? ColorSuccess : ColorDanger;

        string headline = success
            ? (_options.Uninstall ? _strings.UninstallSuccessTitle : _strings.InstallSuccessTitle)
            : _strings.ErrorTitle;
        string detail = success
            ? (_options.Uninstall ? _strings.UninstallSuccessDetail : _strings.InstallSuccessDetail)
            : _errorMessage;

        // Status indicator dot
        FillRoundedBadge(dc, innerLeft, cardTop + S(26), S(12), badgeColor);
        DrawSingleLineText(dc, headline, _fontTitle, ColorTextPrimary, innerLeft + S(22), cardTop + S(18), innerRight);
        DrawWrappedText(dc, detail, _fontBody, ColorTextSecondary, innerLeft, cardTop + S(62), innerRight, cardTop + S(160));

        if (success && !_options.Uninstall)
            DrawCheckbox(dc, HitId.ChkLaunch, _options.LaunchAfterInstall, _strings.LaunchAfterInstallLabel);
    }

    private void DrawCheckbox(nint dc, HitId id, bool isChecked, string label)
    {
        if (!TryGetHitRect(id, out HitRect hr))
            return;

        bool hovered = _hoverId == id;
        if (hovered)
            DrawRoundedPanel(dc, hr.Left - S(6), hr.Top + S(1), hr.Right + S(6), hr.Bottom - S(1), S(6), ColorElevated, ColorElevated);

        int boxSize = S(18);
        int boxY = hr.Top + ((hr.Bottom - hr.Top - boxSize) / 2);
        uint bg = isChecked ? ColorAccent : ColorElevated;
        uint border = isChecked ? ColorAccent : (hovered ? ColorTextSecondary : ColorBorderAccent);
        DrawRoundedPanel(dc, hr.Left, boxY, hr.Left + boxSize, boxY + boxSize, S(4), bg, border);

        if (isChecked)
        {
            nint pen = CreatePen(0, Math.Max(2, S(2)), ColorWhite);
            nint oldPen = SelectObject(dc, pen);
            _ = MoveToEx(dc, hr.Left + S(4), boxY + S(9), 0);
            _ = LineTo(dc, hr.Left + S(7), boxY + S(13));
            _ = LineTo(dc, hr.Left + S(14), boxY + S(5));
            _ = SelectObject(dc, oldPen);
            _ = DeleteObject(pen);
        }

        DrawSingleLineText(dc, label, _fontBody, ColorTextPrimary, hr.Left + boxSize + S(10), hr.Top + S(6), hr.Right);
    }

    private void DrawActionButton(nint dc, HitId id, string text, bool primary, bool danger)
    {
        if (!TryGetHitRect(id, out HitRect hr))
            return;

        bool hovered = _hoverId == id;
        bool pressed = _pressedId == id && hovered;

        uint bg;
        uint border;
        if (primary)
        {
            bg = danger
                ? (hovered ? ColorDangerHover : ColorDanger)
                : (hovered ? ColorAccentHover : ColorAccent);
            border = bg;
        }
        else
        {
            bg = pressed ? ColorCard : (hovered ? ColorHover : ColorElevated);
            border = ColorBorderAccent;
        }

        DrawRoundedPanel(dc, hr.Left, hr.Top, hr.Right, hr.Bottom, S(7), bg, border);
        DrawCenteredText(dc, text, _fontBodyBold, ColorTextPrimary, hr.Left, hr.Top, hr.Right, hr.Bottom);
    }

    private void DrawSecondaryButtonRect(nint dc, HitId id, string text) =>
        DrawActionButton(dc, id, text, primary: false, danger: false);

    private bool TryGetHitRect(HitId id, out HitRect rect)
    {
        foreach (HitRect item in _hits)
        {
            if (item.Id == id)
            {
                rect = item;
                return true;
            }
        }
        rect = default;
        return false;
    }

    private HitId HitTest(int x, int y)
    {
        foreach (HitRect item in _hits)
        {
            if (item.Contains(x, y))
                return item.Id;
        }
        return HitId.None;
    }

    private void HandleHitActivated(HitId id)
    {
        switch (id)
        {
            case HitId.Browse:
                string currentDir = ReadEditPath();
                string? picked = WindowsShellIntegration.BrowseForFolder(_hwnd, _strings.BrowseTitle, currentDir);
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    string adjusted = AdjustPickedFolder(picked);
                    _options.InstallDir = adjusted;
                    SetWindowTextW(_editHwnd, adjusted);
                }
                break;

            case HitId.ChkDesktop:
                _options.CreateDesktopShortcut = !_options.CreateDesktopShortcut;
                _ = InvalidateRect(_hwnd, 0, 0);
                break;

            case HitId.ChkStartMenu:
                _options.CreateStartMenuShortcuts = !_options.CreateStartMenuShortcuts;
                _ = InvalidateRect(_hwnd, 0, 0);
                break;

            case HitId.ChkAutostart:
                _options.EnableAutostart = !_options.EnableAutostart;
                _ = InvalidateRect(_hwnd, 0, 0);
                break;

            case HitId.ChkLaunch:
                _options.LaunchAfterInstall = !_options.LaunchAfterInstall;
                _ = InvalidateRect(_hwnd, 0, 0);
                break;

            case HitId.ChkPurgeData:
                _options.PurgeUserDataOnUninstall = !_options.PurgeUserDataOnUninstall;
                _ = InvalidateRect(_hwnd, 0, 0);
                break;

            case HitId.Secondary:
                if (_stage is Stage.Options or Stage.UninstallConfirm)
                {
                    _options.LaunchAfterInstall = false;
                    _ = DestroyWindow(_hwnd);
                }
                break;

            case HitId.Primary:
                if (_stage == Stage.Options)
                    StartInstallWorker();
                else if (_stage == Stage.UninstallConfirm)
                    StartUninstallWorker();
                else if (_stage is Stage.Succeeded or Stage.Failed)
                    _ = DestroyWindow(_hwnd);
                break;
        }
    }

    private static string AdjustPickedFolder(string picked)
    {
        string trimmed = picked.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Path.GetFileName(trimmed), "OpenPerf", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        // Append the application name when the user selects a parent directory.
        if (Directory.Exists(trimmed) && Directory.EnumerateFileSystemEntries(trimmed).Any())
            return Path.Combine(trimmed, "OpenPerf");
        return trimmed;
    }

    private string ReadEditPath()
    {
        if (_editHwnd == 0)
            return _options.InstallDir;

        int len = GetWindowTextLengthW(_editHwnd);
        if (len <= 0)
            return string.Empty;

        char[] buf = new char[len + 1];
        fixed (char* ptr = buf)
        {
            int copied = GetWindowTextW(_editHwnd, ptr, buf.Length);
            return new string(buf, 0, copied).Trim();
        }
    }

    private void StartInstallWorker()
    {
        _options.InstallDir = ReadEditPath();
        if (!InstallEngine.IsValidInstallDirectory(_options.InstallDir))
        {
            _errorMessage = _strings.InvalidDirectoryMessage;
            _stage = Stage.Failed;
            SyncControlsVisibility();
            return;
        }

        StartWorker(progress => InstallEngine.Install(_options, _strings, progress));
    }

    private void StartUninstallWorker() => StartWorker(progress =>
        InstallEngine.Uninstall(_options.InstallDir, _options.PurgeUserDataOnUninstall, _strings, progress));

    private void StartWorker(Action<Action<int, string>> operation)
    {
        _stage = Stage.Working;
        _progressPercent = 2;
        _progressMessage = _strings.StepStoppingProcesses;
        _workerSucceeded = null;
        SyncControlsVisibility();

        try
        {
            if (SetTimer(_hwnd, WorkerTimer, 50, 0) == 0)
                throw new InvalidOperationException("Could not start the installer progress timer.");

            var worker = new Thread(() =>
            {
                try
                {
                    operation((percent, message) =>
                    {
                        lock (_stateLock)
                        {
                            _progressPercent = percent;
                            _progressMessage = message;
                        }
                    });
                    lock (_stateLock)
                        _workerSucceeded = true;
                }
                catch (Exception ex)
                {
                    lock (_stateLock)
                    {
                        _errorMessage = ex.Message;
                        _workerSucceeded = false;
                    }
                }
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            _worker = worker;
        }
        catch (Exception ex)
        {
            _ = KillTimer(_hwnd, WorkerTimer);
            _errorMessage = ex.Message;
            _stage = Stage.Failed;
            SyncControlsVisibility();
        }
    }

    private void PollWorker()
    {
        bool? succeeded;
        lock (_stateLock)
            succeeded = _workerSucceeded;
        if (succeeded.HasValue)
        {
            _ = KillTimer(_hwnd, WorkerTimer);
            _stage = succeeded.Value ? Stage.Succeeded : Stage.Failed;
            SyncControlsVisibility();
        }
        else
        {
            _ = InvalidateRect(_hwnd, 0, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        nint ptr = GetWindowLongPtrW(hwnd, GwlpUserData);
        if (ptr == 0 || GCHandle.FromIntPtr(ptr).Target is not InstallerWindow self)
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        switch (msg)
        {
            case WmEraseBkgnd:
                return 1;

            case WmPaint:
                self.OnPaint(hwnd);
                return 0;

            case WmSize:
                self.LayoutAndRepaint();
                return 0;

            case WmGetMinMaxInfo:
                return 0;

            case WmDpiChanged:
                uint newDpi = unchecked((uint)wParam.ToUInt64()) & 0xFFFF;
                if (newDpi > 0)
                {
                    self._dpi = newDpi;
                    self.RecreateFonts();
                    Rect* suggested = (Rect*)lParam;
                    if (suggested is not null)
                    {
                        _ = SetWindowPos(hwnd, 0, suggested->Left, suggested->Top,
                            suggested->Right - suggested->Left, suggested->Bottom - suggested->Top,
                            0x0004 | 0x0010);
                    }
                    self.LayoutAndRepaint();
                }
                return 0;

            case WmCtlColorEdit:
                if (lParam == self._editHwnd)
                {
                    _ = SetTextColor((nint)wParam, ColorTextPrimary);
                    _ = SetBkColor((nint)wParam, ColorElevated);
                    return self._editBrush;
                }
                break;

            case WmMouseMove:
                self.OnMouseMove(lParam);
                return 0;

            case WmMouseLeave:
                self._trackingMouse = false;
                if (self._hoverId != HitId.None)
                {
                    self._hoverId = HitId.None;
                    _ = InvalidateRect(hwnd, 0, 0);
                }
                return 0;

            case WmLButtonDown:
                int dx = (short)(lParam.ToInt64() & 0xFFFF);
                int dy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                self._pressedId = self.HitTest(dx, dy);
                if (self._pressedId != HitId.None)
                {
                    _ = SetCapture(hwnd);
                    _ = InvalidateRect(hwnd, 0, 0);
                }
                return 0;

            case WmLButtonUp:
                _ = ReleaseCapture();
                int ux = (short)(lParam.ToInt64() & 0xFFFF);
                int uy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                HitId released = self.HitTest(ux, uy);
                HitId pressed = self._pressedId;
                self._pressedId = HitId.None;
                _ = InvalidateRect(hwnd, 0, 0);
                if (pressed != HitId.None && pressed == released)
                    self.HandleHitActivated(released);
                return 0;

            case WmTimer when wParam == WorkerTimer:
                if (self._stage == Stage.Working)
                    self.PollWorker();
                return 0;

            case WmKeyDown:
                uint vk = unchecked((uint)wParam.ToUInt64());
                if (vk == 0x1B && self._stage != Stage.Working) // VK_ESCAPE
                {
                    if (self._stage != Stage.Succeeded)
                        self._options.LaunchAfterInstall = false;
                    _ = DestroyWindow(hwnd);
                    return 0;
                }
                if (vk == 0x0D && self._stage is Stage.Options or Stage.UninstallConfirm or Stage.Succeeded or Stage.Failed) // VK_RETURN
                {
                    self.HandleHitActivated(HitId.Primary);
                    return 0;
                }
                break;

            case WmClose:
                if (self._stage == Stage.Working)
                    return 0;
                if (self._stage != Stage.Succeeded)
                    self._options.LaunchAfterInstall = false;
                _ = DestroyWindow(hwnd);
                return 0;

            case WmDestroy:
                _ = KillTimer(hwnd, WorkerTimer);
                self._hwnd = 0;
                PostQuitMessage(0);
                return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void OnMouseMove(nint lParam)
    {
        if (!_trackingMouse)
        {
            var tme = new TrackMouseEventStruct
            {
                CbSize = (uint)sizeof(TrackMouseEventStruct),
                DwFlags = 0x00000002, // TME_LEAVE
                HwndTrack = _hwnd
            };
            _trackingMouse = TrackMouseEvent(ref tme) != 0;
        }

        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        HitId next = HitTest(x, y);
        if (next != _hoverId)
        {
            _hoverId = next;
            _ = InvalidateRect(_hwnd, 0, 0);
        }

        _ = SetCursor(LoadCursorW(0, next != HitId.None ? 32649 : 32512)); // IDC_HAND : IDC_ARROW
    }

    private void CleanupGdiResources()
    {
        DeleteObjectIfSet(ref _editBrush);
        DeleteObjectIfSet(ref _fontTitle);
        DeleteObjectIfSet(ref _fontSubtitle);
        DeleteObjectIfSet(ref _fontBody);
        DeleteObjectIfSet(ref _fontBodyBold);
        DeleteObjectIfSet(ref _fontSmall);
    }

    private static void DeleteObjectIfSet(ref nint obj)
    {
        if (obj != 0)
        {
            _ = DeleteObject(obj);
            obj = 0;
        }
    }

    private static void FillSolidRect(nint dc, int left, int top, int right, int bottom, uint color)
    {
        nint brush = CreateSolidBrush(color);
        var rc = new Rect { Left = left, Top = top, Right = right, Bottom = bottom };
        _ = FillRect(dc, in rc, brush);
        _ = DeleteObject(brush);
    }

    private static void DrawRoundedPanel(nint dc, int left, int top, int right, int bottom, int radius, uint fill, uint border)
    {
        nint brush = CreateSolidBrush(fill);
        nint pen = CreatePen(0, 1, border);
        nint oldBrush = SelectObject(dc, brush);
        nint oldPen = SelectObject(dc, pen);
        _ = RoundRect(dc, left, top, right, bottom, radius * 2, radius * 2);
        _ = SelectObject(dc, oldBrush);
        _ = SelectObject(dc, oldPen);
        _ = DeleteObject(brush);
        _ = DeleteObject(pen);
    }

    private static void FillRoundedBadge(nint dc, int left, int top, int size, uint color) =>
        DrawRoundedPanel(dc, left, top, left + size, top + size, size / 2, color, color);

    private static void DrawSingleLineText(nint dc, string text, nint font, uint color, int left, int top, int right)
    {
        nint oldFont = SelectObject(dc, font);
        _ = SetTextColor(dc, color);
        var rc = new Rect { Left = left, Top = top, Right = right, Bottom = top + 120 };
        fixed (char* ptr = text)
            _ = DrawTextW(dc, ptr, text.Length, ref rc, 0x00000020 | 0x00008000); // DT_SINGLELINE | DT_END_ELLIPSIS
        _ = SelectObject(dc, oldFont);
    }

    private static void DrawRightAlignedText(nint dc, string text, nint font, uint color, int left, int top, int right)
    {
        nint oldFont = SelectObject(dc, font);
        _ = SetTextColor(dc, color);
        var rc = new Rect { Left = left, Top = top, Right = right, Bottom = top + 60 };
        fixed (char* ptr = text)
            _ = DrawTextW(dc, ptr, text.Length, ref rc, 0x00000002 | 0x00000020); // DT_RIGHT | DT_SINGLELINE
        _ = SelectObject(dc, oldFont);
    }

    private static void DrawCenteredText(nint dc, string text, nint font, uint color, int left, int top, int right, int bottom)
    {
        nint oldFont = SelectObject(dc, font);
        _ = SetTextColor(dc, color);
        var rc = new Rect { Left = left, Top = top, Right = right, Bottom = bottom };
        fixed (char* ptr = text)
            _ = DrawTextW(dc, ptr, text.Length, ref rc, 0x00000001 | 0x00000004 | 0x00000020); // DT_CENTER | DT_VCENTER | DT_SINGLELINE
        _ = SelectObject(dc, oldFont);
    }

    private static void DrawWrappedText(nint dc, string text, nint font, uint color, int left, int top, int right, int bottom)
    {
        nint oldFont = SelectObject(dc, font);
        _ = SetTextColor(dc, color);
        var rc = new Rect { Left = left, Top = top, Right = right, Bottom = bottom };
        fixed (char* ptr = text)
            _ = DrawTextW(dc, ptr, text.Length, ref rc, 0x00000010); // DT_WORDBREAK
        _ = SelectObject(dc, oldFont);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint CbSize; public Rect RcMonitor; public Rect RcWork; public uint DwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint Hwnd; public uint Message; public nuint WParam; public nint LParam; public uint Time; public Point Pt; public uint LPrivate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct { public nint Hdc; public int FErase; public Rect RcPaint; public int FRestore; public int FIncUpdate; public fixed byte RgbReserved[32]; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventStruct { public uint CbSize; public uint DwFlags; public nint HwndTrack; public uint DwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint CbSize, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra, CbWndExtra;
        public nint HInstance, HIcon, HCursor, HbrBackground;
        public char* LpszMenuName, LpszClassName;
        public nint HIconSm;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetModuleHandleW(nint lpModuleName);

    [LibraryImport("kernel32.dll")]
    private static partial int MulDiv(int nNumber, int nNumerator, int nDenominator);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(in WndClassExW wc);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int UnregisterClassW(string lpClassName, nint hInstance);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ShowWindow(nint hwnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    private static partial int UpdateWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int MoveWindow(nint hwnd, int x, int y, int nWidth, int nHeight, int bRepaint);

    [LibraryImport("user32.dll")]
    private static partial int SetWindowPos(nint hwnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    private static partial int GetClientRect(nint hwnd, out Rect lpRect);

    [LibraryImport("user32.dll")]
    private static partial int InvalidateRect(nint hwnd, nint lpRect, int bErase);

    [LibraryImport("user32.dll")]
    private static partial int AdjustWindowRectEx(ref Rect lpRect, uint dwStyle, int bMenu, uint dwExStyle);

    [LibraryImport("user32.dll")]
    private static partial int AdjustWindowRectExForDpi(ref Rect lpRect, uint dwStyle, int bMenu, uint dwExStyle, uint dpi);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    private static partial int GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hwnd, int nIndex);

    [LibraryImport("user32.dll")]
    private static partial nint SetWindowLongPtrW(nint hwnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out Msg lpMsg, nint hwnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    private static partial int TranslateMessage(in Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll")]
    private static partial nuint SetTimer(nint hwnd, nuint id, uint milliseconds, nint procedure);

    [LibraryImport("user32.dll")]
    private static partial int KillTimer(nint hwnd, nuint id);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint LoadCursorW(nint hInstance, nint lpCursorName);

    [LibraryImport("user32.dll")]
    private static partial nint SetCursor(nint hCursor);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint hInstance, nint lpIconName);

    [LibraryImport("user32.dll")]
    private static partial int DestroyIcon(nint hIcon);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconFromResourceEx(byte* presbits, uint dwResSize, int fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

    [LibraryImport("user32.dll")]
    private static partial nint BeginPaint(nint hwnd, out PaintStruct lpPaint);

    [LibraryImport("user32.dll")]
    private static partial int EndPaint(nint hwnd, in PaintStruct lpPaint);

    [LibraryImport("user32.dll")]
    private static partial int FillRect(nint hdc, in Rect lprc, nint hbr);

    [LibraryImport("user32.dll")]
    private static partial int DrawTextW(nint hdc, char* lpchText, int cchText, ref Rect lprc, uint format);

    [LibraryImport("user32.dll")]
    private static partial int TrackMouseEvent(ref TrackMouseEventStruct lpEventTrack);

    [LibraryImport("user32.dll")]
    private static partial nint SetCapture(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseCapture();

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextW(nint hwnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetWindowTextW(nint hwnd, string lpString);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string lpszFile, int nIconIndex, nint* phiconLarge, nint* phiconSmall, uint nIcons);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, void* pvAttribute, uint cbAttribute);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateSolidBrush(uint color);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreatePen(int iStyle, int cWidth, uint color);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, char* pszFaceName);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint ho);

    [LibraryImport("gdi32.dll")]
    private static partial int BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);

    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetBkColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll")]
    private static partial int RoundRect(nint hdc, int left, int top, int right, int bottom, int width, int height);

    [LibraryImport("gdi32.dll")]
    private static partial int MoveToEx(nint hdc, int x, int y, nint lppt);

    [LibraryImport("gdi32.dll")]
    private static partial int LineTo(nint hdc, int x, int y);
}
