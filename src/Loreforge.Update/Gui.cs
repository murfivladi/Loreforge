using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Loreforge.Update;

/// <summary>Что показывает окно установщика.</summary>
internal sealed class GuiState
{
    public string Heading = "";
    public string Text = "";
    public string Detail = "";
    public double Progress = -1;   // 0..1; меньше нуля — полосы нет
    public bool Busy;              // идёт работа: кнопок нет, закрыть нельзя
    public string? Primary;
    public string? Secondary;
    public bool Danger;
    public Action? OnPrimary;
    public Action? OnSecondary;

    public GuiState Clone() => (GuiState)MemberwiseClone();
}

/// <summary>
/// Окно установщика на чистом Win32 + GDI/GDI+: никаких WPF/WinForms, поэтому
/// LoreforgeSetup.exe остаётся одним маленьким нативным файлом (NativeAOT).
/// Рисуется целиком вручную: тёмная карточка, иконка, крупный заголовок,
/// сглаженные кнопки и полоса прогресса, скруглённые углы Windows 11.
/// </summary>
internal static unsafe partial class Gui
{
    private const int W = 560, H = 360;

    // Палитра (как в тёмной теме приложения), 0xRRGGBB
    private const uint CBg = 0x18171F, CBg3 = 0x282733, CBg4 = 0x363543, CLine = 0x3B3A48,
        CText = 0xECEAF3, CMuted = 0xA29FB0, CFaint = 0x7F7C8E,
        CAccent = 0xD9AE5B, CAccentHover = 0xE6BE70, CAccentText = 0x1B1407,
        CDanger = 0xE5534B, CDangerHover = 0xEE6A62, CCloseHover = 0xC42B1C;

    private static readonly object Sync = new();
    private static GuiState _state = new();
    private static nint _hwnd;
    private static float _scale = 1f;
    private static int _hover;              // 0 — ничего, 1 — основная, 2 — вторая, 3 — закрыть
    private static Rect _primary, _secondary, _close;
    private static nint _icon, _fontHead, _fontText, _fontDetail, _fontButton, _fontGlyph;
    private static nint _gdipToken;

    // ═════════════════════════ Публичный API ═════════════════════════

    /// <summary>Показать окно и крутить цикл сообщений до закрытия.</summary>
    public static void Run(GuiState state, Action? onShown = null)
    {
        _state = state;
        StartGdiPlus();

        var hInst = GetModuleHandleW(null);
        _scale = GetDpiForSystem() / 96f;
        CreateResources();

        var smallIcon = ExtractIcon((int)(16 * _scale));
        var bigIcon = ExtractIcon((int)(32 * _scale));

        fixed (char* className = "LoreforgeSetupWindow")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = CS_HREDRAW | CS_VREDRAW | CS_DROPSHADOW,
                lpfnWndProc = &WndProc,
                hInstance = hInst,
                hCursor = LoadCursorW(0, (nint)32512),
                hIcon = bigIcon,
                hIconSm = smallIcon,
                lpszClassName = className,
            };
            RegisterClassExW(&wc);

            RECT work;
            SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0);
            int w = (int)(W * _scale), h = (int)(H * _scale);
            int x = work.left + (work.right - work.left - w) / 2;
            int y = work.top + (work.bottom - work.top - h) / 2;

            _hwnd = CreateWindowExW(WS_EX_APPWINDOW, className, "Loreforge",
                WS_POPUP | WS_SYSMENU | WS_MINIMIZEBOX, x, y, w, h, 0, 0, hInst, 0);
        }
        if (_hwnd == 0) throw new InvalidOperationException("Не удалось создать окно установщика.");

        var dpi = GetDpiForWindow(_hwnd);
        if (dpi != 0 && Math.Abs(dpi / 96f - _scale) > 0.01f)
        {
            _scale = dpi / 96f;
            CreateResources();
            SetWindowPos(_hwnd, 0, 0, 0, (int)(W * _scale), (int)(H * _scale), SWP_NOMOVE | SWP_NOZORDER);
        }

        StyleFrame(_hwnd);
        ShowWindow(_hwnd, 5);
        SetForegroundWindow(_hwnd);
        UpdateWindow(_hwnd);

        onShown?.Invoke();

        MSG msg;
        while (GetMessageW(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        _hwnd = 0;
    }

    /// <summary>Изменить состояние окна (из любого потока).</summary>
    public static void Set(Action<GuiState> change)
    {
        lock (Sync) change(_state);
        if (_hwnd != 0) InvalidateRect(_hwnd, null, 0);
    }

    public static void Close()
    {
        if (_hwnd != 0) PostMessageW(_hwnd, WM_APP_CLOSE, 0, 0);
    }

    /// <summary>Запустить работу в фоне, показывая прогресс.</summary>
    public static void RunWork(string heading, string text, Action<Action<string, double>> work,
        Action onSuccess, Action<Exception>? onError = null)
    {
        Set(s =>
        {
            s.Busy = true;
            s.Heading = heading;
            s.Text = text;
            s.Detail = "Подготовка…";
            s.Progress = 0;
        });

        var t = new Thread(() =>
        {
            try
            {
                work((detail, progress) => Set(s =>
                {
                    s.Detail = detail;
                    if (progress >= 0) s.Progress = Math.Clamp(progress, 0, 1);
                }));
                Set(s => { s.Busy = false; s.Progress = 1; });
                onSuccess();
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                if (onError != null) onError(ex);
                else ShowError(ex);
            }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    public static void ShowError(Exception ex) => Set(s =>
    {
        s.Busy = false;
        s.Danger = false;
        s.Heading = "Не получилось";
        s.Text = ex.Message;
        s.Detail = "Подробности в журнале: " + Log.FilePath;
        s.Progress = -1;
        s.Primary = "Закрыть";
        s.Secondary = null;
        s.OnPrimary = Close;
        s.OnSecondary = null;
    });

    // ═════════════════════════ Окно ═════════════════════════

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                {
                    var pt = new POINT { x = (short)(lParam & 0xFFFF), y = (short)((lParam >> 16) & 0xFFFF) };
                    ScreenToClient(hwnd, &pt);
                    return HitTest(pt.x, pt.y) != 0 ? HTCLIENT : HTCAPTION;
                }
                case WM_MOUSEMOVE:
                {
                    var hit = HitTest((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                    if (hit != _hover) { _hover = hit; InvalidateRect(hwnd, null, 0); }
                    var tme = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE, hwndTrack = hwnd };
                    TrackMouseEvent(&tme);
                    return 0;
                }
                case WM_MOUSELEAVE:
                    if (_hover != 0) { _hover = 0; InvalidateRect(hwnd, null, 0); }
                    return 0;
                case WM_LBUTTONUP:
                    Click(HitTest((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)));
                    return 0;
                case WM_KEYDOWN:
                    if (wParam == VK_RETURN) Click(1);
                    else if (wParam == VK_ESCAPE) Click(_state.Secondary != null ? 2 : 3);
                    return 0;
                case WM_SETCURSOR:
                    if ((lParam & 0xFFFF) == HTCLIENT && _hover != 0)
                    {
                        SetCursor(LoadCursorW(0, (nint)32649)); // рука
                        return 1;
                    }
                    break;
                case WM_ERASEBKGND:
                    return 1;
                case WM_PAINT:
                {
                    PAINTSTRUCT ps;
                    var hdc = BeginPaint(hwnd, &ps);
                    RECT rc;
                    GetClientRect(hwnd, &rc);
                    var mem = CreateCompatibleDC(hdc);
                    var bmp = CreateCompatibleBitmap(hdc, rc.right, rc.bottom);
                    var old = SelectObject(mem, bmp);
                    GuiState snapshot;
                    lock (Sync) snapshot = _state.Clone();
                    Paint(mem, snapshot, _hover);
                    BitBlt(hdc, 0, 0, rc.right, rc.bottom, mem, 0, 0, SRCCOPY);
                    SelectObject(mem, old);
                    DeleteObject(bmp);
                    DeleteDC(mem);
                    EndPaint(hwnd, &ps);
                    return 0;
                }
                case WM_DPICHANGED:
                {
                    _scale = (wParam & 0xFFFF) / 96f;
                    CreateResources();
                    var r = (RECT*)lParam;
                    SetWindowPos(hwnd, 0, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE);
                    InvalidateRect(hwnd, null, 0);
                    return 0;
                }
                case WM_CLOSE:
                    if (!_state.Busy) DestroyWindow(hwnd);
                    return 0;
                case WM_APP_CLOSE:
                    DestroyWindow(hwnd);
                    return 0;
                case WM_DESTROY:
                    PostQuitMessage(0);
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Write("WndProc: " + ex);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static int HitTest(int x, int y)
    {
        GuiState s;
        lock (Sync) s = _state;
        if (!s.Busy)
        {
            if (s.Primary != null && _primary.Contains(x, y)) return 1;
            if (s.Secondary != null && _secondary.Contains(x, y)) return 2;
            if (_close.Contains(x, y)) return 3;
        }
        return 0;
    }

    private static void Click(int target)
    {
        Action? action;
        lock (Sync)
        {
            if (_state.Busy || target == 0) return;
            action = target switch
            {
                1 when _state.Primary != null => _state.OnPrimary,
                2 when _state.Secondary != null => _state.OnSecondary ?? Close,
                3 => _state.OnSecondary ?? Close,
                _ => null,
            };
        }
        _hover = 0;
        action?.Invoke();
    }

    // ═════════════════════════ Рисование ═════════════════════════

    private static void Paint(nint hdc, GuiState s, int hover)
    {
        float k = _scale;
        int S(float v) => (int)MathF.Round(v * k);
        int width = S(W), height = S(H);

        // Фон
        var bg = CreateSolidBrush(Rgb(CBg));
        var full = new RECT { right = width, bottom = height };
        FillRect(hdc, &full, bg);
        DeleteObject(bg);

        // Раскладка кнопок
        SelectObject(hdc, _fontButton);
        int btnH = S(38), btnY = height - S(30) - btnH, right = width - S(32);
        _primary = default;
        _secondary = default;
        if (!s.Busy && s.Primary != null)
        {
            int pw = Math.Max(S(120), MeasureText(hdc, s.Primary) + S(44));
            _primary = new Rect(right - pw, btnY, pw, btnH);
            right -= pw + S(10);
        }
        if (!s.Busy && s.Secondary != null)
        {
            int sw = Math.Max(S(100), MeasureText(hdc, s.Secondary) + S(40));
            _secondary = new Rect(right - sw, btnY, sw, btnH);
        }
        _close = new Rect(width - S(46), 0, S(46), S(36));

        // Фигуры — GDI+ со сглаживанием
        nint g;
        GdipCreateFromHDC(hdc, &g);
        GdipSetSmoothingMode(g, 4);
        GdipSetPixelOffsetMode(g, 4);

        // Мягкое золотое свечение в правом верхнем углу
        FillEllipse(g, Argb(10, CAccent), width - S(250), -S(260), S(520), S(520));
        FillEllipse(g, Argb(10, CAccent), width - S(170), -S(180), S(360), S(360));
        FillEllipse(g, Argb(12, CAccent), width - S(100), -S(110), S(220), S(220));

        // Подложка под иконку
        FillRoundRect(g, Argb(255, CBg3), S(40), S(40), S(72), S(72), S(18));

        if (s.Progress >= 0 && (s.Busy || s.Progress < 1))
        {
            int barY = s.Busy ? height - S(58) : btnY - S(26);
            int barW = width - S(80);
            FillRoundRect(g, Argb(255, CBg3), S(40), barY, barW, S(6), S(3));
            var p = (float)Math.Clamp(s.Progress, 0, 1);
            if (p > 0) FillRoundRect(g, Argb(255, CAccent), S(40), barY, Math.Max(S(6), (int)(barW * p)), S(6), S(3));
        }

        if (!_primary.IsEmpty)
        {
            uint fill = s.Danger ? (hover == 1 ? CDangerHover : CDanger) : (hover == 1 ? CAccentHover : CAccent);
            FillRoundRect(g, Argb(255, fill), _primary.X, _primary.Y, _primary.W, _primary.H, S(9));
        }
        if (!_secondary.IsEmpty)
        {
            FillRoundRect(g, Argb(255, hover == 2 ? CBg4 : CBg3), _secondary.X, _secondary.Y, _secondary.W, _secondary.H, S(9));
        }
        if (hover == 3 && !s.Busy)
            FillRoundRect(g, Argb(255, CCloseHover), _close.X, _close.Y - S(10), _close.W + S(10), _close.H + S(10), S(8));

        GdipDeleteGraphics(g);

        // Иконка
        if (_icon != 0)
            DrawIconEx(hdc, S(48), S(48), _icon, S(56), S(56), 0, 0, DI_NORMAL);

        // Текст — GDI с ClearType
        SetBkMode(hdc, TRANSPARENT);

        DrawTextIn(hdc, _fontHead, CText, s.Heading, S(40), S(132), width - S(40), S(172), DT_SINGLELINE | DT_END_ELLIPSIS);
        DrawTextIn(hdc, _fontText, CMuted, s.Text, S(40), S(176), width - S(40), S(232), DT_WORDBREAK | DT_END_ELLIPSIS);

        int detailBottom = s.Busy ? height - S(68) : (s.Progress >= 0 && s.Progress < 1 ? btnY - S(34) : btnY - S(12));
        int detailTop = s.Busy ? height - S(110) : S(236);
        DrawTextIn(hdc, _fontDetail, s.Busy ? CMuted : CFaint, s.Detail, S(40), detailTop, width - S(40), detailBottom,
            DT_WORDBREAK | (s.Busy ? DT_BOTTOM | DT_SINGLELINE | DT_END_ELLIPSIS : 0));

        if (s.Busy && s.Progress >= 0)
        {
            var pct = $"{(int)Math.Round(s.Progress * 100)}%";
            DrawTextIn(hdc, _fontDetail, CMuted, pct, S(40), detailTop, width - S(40), detailBottom,
                DT_RIGHT | DT_BOTTOM | DT_SINGLELINE);
        }

        if (!_primary.IsEmpty)
            DrawTextIn(hdc, _fontButton, s.Danger ? 0xFFFFFF : CAccentText, s.Primary!,
                _primary.X, _primary.Y, _primary.X + _primary.W, _primary.Y + _primary.H, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        if (!_secondary.IsEmpty)
            DrawTextIn(hdc, _fontButton, CText, s.Secondary!,
                _secondary.X, _secondary.Y, _secondary.X + _secondary.W, _secondary.Y + _secondary.H, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

        if (!s.Busy)
            DrawTextIn(hdc, _fontGlyph, hover == 3 ? 0xFFFFFF : CMuted, "",
                _close.X, _close.Y, _close.X + _close.W, _close.Y + _close.H, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
    }

    private static void DrawTextIn(nint hdc, nint font, uint color, string text, int l, int t, int r, int b, uint flags)
    {
        if (string.IsNullOrEmpty(text) || b <= t) return;
        SelectObject(hdc, font);
        SetTextColor(hdc, Rgb(color));
        var rc = new RECT { left = l, top = t, right = r, bottom = b };
        fixed (char* p = text) DrawTextW(hdc, p, text.Length, &rc, flags | DT_NOPREFIX);
    }

    private static int MeasureText(nint hdc, string text)
    {
        SIZE size;
        fixed (char* p = text) GetTextExtentPoint32W(hdc, p, text.Length, &size);
        return size.cx;
    }

    private static void FillRoundRect(nint g, uint argb, int x, int y, int w, int h, int r)
    {
        nint brush, path;
        GdipCreateSolidFill(argb, &brush);
        GdipCreatePath(0, &path);
        float d = Math.Min(r * 2, Math.Min(w, h));
        GdipAddPathArc(path, x, y, d, d, 180, 90);
        GdipAddPathArc(path, x + w - d, y, d, d, 270, 90);
        GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0, 90);
        GdipAddPathArc(path, x, y + h - d, d, d, 90, 90);
        GdipClosePathFigure(path);
        GdipFillPath(g, brush, path);
        GdipDeletePath(path);
        GdipDeleteBrush(brush);
    }

    private static void FillEllipse(nint g, uint argb, int x, int y, int w, int h)
    {
        nint brush;
        GdipCreateSolidFill(argb, &brush);
        GdipFillEllipseI(g, brush, x, y, w, h);
        GdipDeleteBrush(brush);
    }

    // ═════════════════════════ Ресурсы ═════════════════════════

    private static void CreateResources()
    {
        foreach (var h in new[] { _fontHead, _fontText, _fontDetail, _fontButton, _fontGlyph })
            if (h != 0) DeleteObject(h);
        _fontHead = MakeFont(["Segoe UI Variable Display", "Segoe UI"], 27, 600);
        _fontText = MakeFont(["Segoe UI Variable Text", "Segoe UI"], 15, 400);
        _fontDetail = MakeFont(["Segoe UI Variable Text", "Segoe UI"], 13, 400);
        _fontButton = MakeFont(["Segoe UI Variable Text", "Segoe UI"], 14, 600);
        _fontGlyph = MakeFont(["Segoe Fluent Icons", "Segoe MDL2 Assets", "Segoe UI Symbol"], 10, 400);

        if (_icon != 0) DestroyIcon(_icon);
        _icon = ExtractIcon((int)(56 * _scale));
    }

    private static nint MakeFont(string[] faces, float px, int weight)
    {
        var dc = CreateCompatibleDC(0);
        var buf = stackalloc char[64];
        try
        {
            foreach (var face in faces)
            {
                var f = CreateFontW(-(int)MathF.Round(px * _scale), 0, 0, 0, weight, 0, 0, 0,
                    DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, face);
                var old = SelectObject(dc, f);
                var len = GetTextFaceW(dc, 64, buf);
                SelectObject(dc, old);
                if (len > 0 && new string(buf, 0, len - (buf[len - 1] == '\0' ? 1 : 0)).Equals(face, StringComparison.OrdinalIgnoreCase))
                    return f;
                if (face == faces[^1]) return f; // последний вариант берём как есть
                DeleteObject(f);
            }
        }
        finally { DeleteDC(dc); }
        return 0;
    }

    private static nint ExtractIcon(int size)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return 0;
        nint icon = 0;
        uint id = 0;
        fixed (char* p = exe)
            PrivateExtractIconsW(p, 0, size, size, &icon, &id, 1, 0);
        return icon;
    }

    private static void StartGdiPlus()
    {
        if (_gdipToken != 0) return;
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        nint token;
        GdiplusStartup(&token, &input, 0);
        _gdipToken = token;
    }

    private static void StyleFrame(nint hwnd)
    {
        int on = 1, round = 2, border = (int)Rgb(CLine);
        DwmSetWindowAttribute(hwnd, 20, &on, 4);       // тёмный режим
        DwmSetWindowAttribute(hwnd, 33, &round, 4);    // скруглённые углы
        DwmSetWindowAttribute(hwnd, 34, &border, 4);   // цвет рамки
    }

    private static uint Rgb(uint rgb) => ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
    private static uint Argb(byte a, uint rgb) => ((uint)a << 24) | rgb;

    // ═════════════════════════ Превью для CI ═════════════════════════

    /// <summary>Рисует все состояния окна в BMP-файлы без показа окна (для проверки дизайна в GitHub Actions).</summary>
    public static void RenderPreviews(string dir)
    {
        Directory.CreateDirectory(dir);
        StartGdiPlus();
        _scale = 1.5f;
        CreateResources();

        var states = new (string Name, GuiState State, int Hover)[]
        {
            ("setup-confirm", new GuiState
            {
                Heading = "Установить Loreforge",
                Text = "Студия мироздателя для писателей: рукопись, кодекс и связи вашего мира.",
                Detail = $"Версия {Program.Version}  ·  {Program.DefaultInstallDir}\nБудет загружен .NET 10 Desktop Runtime от Microsoft (≈ 60 МБ).\nПрава администратора не нужны.",
                Primary = "Установить", Secondary = "Отмена",
            }, 1),
            ("setup-progress", new GuiState
            {
                Heading = "Устанавливаю Loreforge", Text = "Это займёт несколько секунд.",
                Detail = "Копирую файлы…", Progress = 0.62, Busy = true,
            }, 0),
            ("setup-done", new GuiState
            {
                Heading = "Готово!", Text = "Loreforge установлен. Ярлыки — в меню «Пуск» и на рабочем столе.",
                Primary = "Запустить", Secondary = "Закрыть",
            }, 0),
            ("uninstall-confirm", new GuiState
            {
                Heading = "Удалить Loreforge?", Danger = true,
                Text = "Программа будет удалена с компьютера. Ваши миры (*.loreforge) останутся на месте.",
                Primary = "Удалить", Secondary = "Отмена",
            }, 0),
            ("update-progress", new GuiState
            {
                Heading = "Обновляю Loreforge", Text = "Программа перезапустится сама через пару секунд.",
                Detail = "Распаковываю новую версию…", Progress = 0.35, Busy = true,
            }, 0),
            ("error", new GuiState
            {
                Heading = "Не получилось", Text = "Файл обновления повреждён: контрольная сумма не совпала.",
                Detail = "Подробности в журнале: " + Log.FilePath, Primary = "Закрыть",
            }, 0),
        };

        foreach (var (name, state, hover) in states)
        {
            int w = (int)(W * _scale), h = (int)(H * _scale);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32,
            };
            void* bits;
            var dib = CreateDIBSection(0, &bmi, 0, &bits, 0, 0);
            var dc = CreateCompatibleDC(0);
            var old = SelectObject(dc, dib);
            Paint(dc, state, hover);
            GdiFlush();

            var size = w * h * 4;
            var path = Path.Combine(dir, name + ".bmp");
            using (var fs = File.Create(path))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((ushort)0x4D42);
                bw.Write(14 + 40 + size);
                bw.Write(0);
                bw.Write(14 + 40);
                bw.Write(40); bw.Write(w); bw.Write(-h); bw.Write((ushort)1); bw.Write((ushort)32);
                bw.Write(0); bw.Write(size); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
                bw.Write(new ReadOnlySpan<byte>(bits, size));
            }

            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    // ═════════════════════════ Win32 ═════════════════════════

    private readonly record struct Rect(int X, int Y, int W, int H)
    {
        public bool IsEmpty => W <= 0 || H <= 0;
        public bool Contains(int x, int y) => !IsEmpty && x >= X && y >= Y && x < X + W && y < Y + H;
    }

    private const uint WM_DESTROY = 0x0002, WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_ERASEBKGND = 0x0014,
        WM_SETCURSOR = 0x0020, WM_NCHITTEST = 0x0084, WM_KEYDOWN = 0x0100, WM_MOUSEMOVE = 0x0200,
        WM_LBUTTONUP = 0x0202, WM_MOUSELEAVE = 0x02A3, WM_DPICHANGED = 0x02E0, WM_APP_CLOSE = 0x8001;
    private const nint HTCLIENT = 1, HTCAPTION = 2, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B;
    private const uint WS_POPUP = 0x80000000, WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_EX_APPWINDOW = 0x00040000;
    private const uint CS_HREDRAW = 0x2, CS_VREDRAW = 0x1, CS_DROPSHADOW = 0x20000;
    private const uint SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SPI_GETWORKAREA = 0x30;
    private const uint TME_LEAVE = 0x2, SRCCOPY = 0x00CC0020, DI_NORMAL = 0x3;
    private const uint DT_CENTER = 0x1, DT_RIGHT = 0x2, DT_VCENTER = 0x4, DT_BOTTOM = 0x8, DT_WORDBREAK = 0x10,
        DT_SINGLELINE = 0x20, DT_NOPREFIX = 0x800, DT_END_ELLIPSIS = 0x8000;
    private const int TRANSPARENT = 1;
    private const uint DEFAULT_CHARSET = 1, CLEARTYPE_QUALITY = 5;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; public uint lPrivate; }
    [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT { public nint hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; public fixed byte rgbReserved[32]; }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public nint DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint GetModuleHandleW(string? name);
    [LibraryImport("user32.dll")] private static partial ushort RegisterClassExW(WNDCLASSEXW* wc);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, char* className, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [LibraryImport("user32.dll")] private static partial nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] private static partial int GetMessageW(MSG* msg, nint hwnd, uint min, uint max);
    [LibraryImport("user32.dll")] private static partial int TranslateMessage(MSG* msg);
    [LibraryImport("user32.dll")] private static partial nint DispatchMessageW(MSG* msg);
    [LibraryImport("user32.dll")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll")] private static partial int PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] private static partial int ShowWindow(nint hwnd, int cmd);
    [LibraryImport("user32.dll")] private static partial int UpdateWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int DestroyWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int InvalidateRect(nint hwnd, RECT* rect, int erase);
    [LibraryImport("user32.dll")] private static partial nint BeginPaint(nint hwnd, PAINTSTRUCT* ps);
    [LibraryImport("user32.dll")] private static partial int EndPaint(nint hwnd, PAINTSTRUCT* ps);
    [LibraryImport("user32.dll")] private static partial int GetClientRect(nint hwnd, RECT* rect);
    [LibraryImport("user32.dll")] private static partial int ScreenToClient(nint hwnd, POINT* pt);
    [LibraryImport("user32.dll")] private static partial int TrackMouseEvent(TRACKMOUSEEVENT* tme);
    [LibraryImport("user32.dll")] private static partial nint LoadCursorW(nint inst, nint name);
    [LibraryImport("user32.dll")] private static partial nint SetCursor(nint cursor);
    [LibraryImport("user32.dll")] private static partial int SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [LibraryImport("user32.dll")] private static partial int SystemParametersInfoW(uint action, uint param, void* pv, uint winIni);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int FillRect(nint hdc, RECT* rect, nint brush);
    [LibraryImport("user32.dll")] private static partial int DrawTextW(nint hdc, char* text, int len, RECT* rect, uint format);
    [LibraryImport("user32.dll")] private static partial int DrawIconEx(nint hdc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
    [LibraryImport("user32.dll")] private static partial int DestroyIcon(nint icon);
    [LibraryImport("user32.dll")] private static partial uint PrivateExtractIconsW(char* file, int index, int cx, int cy, nint* icons, uint* ids, uint count, uint flags);

    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint hdc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [LibraryImport("gdi32.dll")] private static partial nint CreateDIBSection(nint hdc, BITMAPINFOHEADER* bmi, uint usage, void** bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint hdc, nint obj);
    [LibraryImport("gdi32.dll")] private static partial int DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")] private static partial int DeleteDC(nint hdc);
    [LibraryImport("gdi32.dll")] private static partial int BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [LibraryImport("gdi32.dll")] private static partial nint CreateSolidBrush(uint color);
    [LibraryImport("gdi32.dll")] private static partial int SetBkMode(nint hdc, int mode);
    [LibraryImport("gdi32.dll")] private static partial uint SetTextColor(nint hdc, uint color);
    [LibraryImport("gdi32.dll")] private static partial int GetTextExtentPoint32W(nint hdc, char* text, int len, SIZE* size);
    [LibraryImport("gdi32.dll")] private static partial int GetTextFaceW(nint hdc, int count, char* face);
    [LibraryImport("gdi32.dll")] private static partial int GdiFlush();
    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike,
        uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);

    [LibraryImport("dwmapi.dll")] private static partial int DwmSetWindowAttribute(nint hwnd, int attr, void* value, int size);

    [LibraryImport("gdiplus.dll")] private static partial int GdiplusStartup(nint* token, GdiplusStartupInput* input, nint output);
    [LibraryImport("gdiplus.dll")] private static partial int GdipCreateFromHDC(nint hdc, nint* graphics);
    [LibraryImport("gdiplus.dll")] private static partial int GdipDeleteGraphics(nint graphics);
    [LibraryImport("gdiplus.dll")] private static partial int GdipSetSmoothingMode(nint graphics, int mode);
    [LibraryImport("gdiplus.dll")] private static partial int GdipSetPixelOffsetMode(nint graphics, int mode);
    [LibraryImport("gdiplus.dll")] private static partial int GdipCreateSolidFill(uint argb, nint* brush);
    [LibraryImport("gdiplus.dll")] private static partial int GdipDeleteBrush(nint brush);
    [LibraryImport("gdiplus.dll")] private static partial int GdipCreatePath(int fillMode, nint* path);
    [LibraryImport("gdiplus.dll")] private static partial int GdipDeletePath(nint path);
    [LibraryImport("gdiplus.dll")] private static partial int GdipAddPathArc(nint path, float x, float y, float w, float h, float start, float sweep);
    [LibraryImport("gdiplus.dll")] private static partial int GdipClosePathFigure(nint path);
    [LibraryImport("gdiplus.dll")] private static partial int GdipFillPath(nint graphics, nint brush, nint path);
    [LibraryImport("gdiplus.dll")] private static partial int GdipFillEllipseI(nint graphics, nint brush, int x, int y, int w, int h);
}
