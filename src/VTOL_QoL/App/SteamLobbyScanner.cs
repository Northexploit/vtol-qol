using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;


public static class SteamLobbyScanner
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    // Освобождение модуля: раньше FreeLibrary не вызывался ни разу, и хендл
    // steam_api64.dll вместе с её состоянием «утекал» на каждое обновление списка.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    // SteamAPI_Init возвращает C++ bool (1 байт): читаем его как I1, а не как
    // 4-байтовый BOOL по умолчанию — иначе мусор в старших битах регистра мог
    // превратить «false» в «true». То же правило для остальных bool-экспортов.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SteamAPI_InitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SteamAPI_ShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SteamAPI_RunCallbacksDelegate();

    // Аксессор любого Flat-интерфейса (SteamAPI_SteamMatchmaking_v009,
    // SteamAPI_SteamUtils_v010, ...): сигнатура у всех одна — () -> IntPtr.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Flat_GetInterfaceDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong Flat_RequestLobbyList(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Flat_AddRequestLobbyListDistanceFilter(IntPtr self, int eLobbyDistanceFilter);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Flat_AddRequestLobbyListResultCountFilter(IntPtr self, int cMaxResults);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong Flat_GetLobbyByIndex(IntPtr self, int iLobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Flat_GetNumLobbyMembers(IntPtr self, ulong steamIDLobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Flat_GetLobbyMemberLimit(IntPtr self, ulong steamIDLobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Flat_GetLobbyDataCount(IntPtr self, ulong steamIDLobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool Flat_GetLobbyDataByIndex(IntPtr self, ulong steamIDLobby, int iLobbyData,
    IntPtr pchKey, int cchKeyBufferSize, IntPtr pchValue, int cchValueBufferSize);

    // ISteamUtils::IsAPICallCompleted — ключ к честному ожиданию ответа Steam:
    // до этого сканер ждал фиксированные 3,5 с и не знал, ответил ли Steam
    // вообще (см. комментарий в FetchPublicLobbiesCore). bool в Flat API —
    // 1-байтовый C++ bool, поэтому явные I1/U1 в маршализации.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool Flat_UtilsIsAPICallCompleted(IntPtr self, ulong hSteamAPICall,
        [MarshalAs(UnmanagedType.U1)] out bool pbFailed);

    // ISteamUtils::GetAPICallResult — забрать тело завершённого вызова
    // (LobbyMatchList_t: uint32 m_nLobbiesMatching) без регистрации колбэка.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool Flat_UtilsGetAPICallResult(IntPtr self, ulong hSteamAPICall, IntPtr pCallback,
        int cubCallback, int iCallbackExpected, [MarshalAs(UnmanagedType.U1)] out bool pbFailed);

    // ISteamUser::BLoggedOn — отличает «Steam запущен, но не авторизован» от
    // «Steam на связи, просто лобби нет». У неавторизованного клиента список
    // публичных лобби всегда пуст, и без этой проверки окно врало про «никто
    // не играет» (см. диагностику в FetchPublicLobbiesCore).
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool Flat_UserLoggedOn(IntPtr self);

    private static T GetExport<T>(IntPtr hMod, string procName) where T : class
    {
        IntPtr p = GetProcAddress(hMod, procName);
        if (p == IntPtr.Zero) throw new Exception("Не найден экспорт Flat API: " + procName);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }

    // Подбор версии Flat-интерфейса: SteamAPI_<Name>_vXXX меняется между SDK, а
    // steam_api64.dll обновляется вместе с игрой независимо от нас. Пробуем
    // версии от новых к старым, чтобы сканер не падал «экспорт не найден»
    // после очередного обновления VTOL VR.
    private static IntPtr ResolveFlatInterface(IntPtr hMod, string baseName, string[] versions, out string usedVersion)
    {
        usedVersion = "";
        for (int i = 0; i < versions.Length; i++)
        {
            IntPtr p = GetProcAddress(hMod, baseName + versions[i]);
            if (p == IntPtr.Zero) continue;
            usedVersion = versions[i];
            Flat_GetInterfaceDelegate fn = (Flat_GetInterfaceDelegate)Marshal.GetDelegateForFunctionPointer(p, typeof(Flat_GetInterfaceDelegate));
            return fn();
        }
        throw new Exception("Не найден экспорт Flat API: " + baseName + "<vXXX>");
    }

    private static bool rawKeysDumped = false;

    public static string DetectActiveVpnOrTunnel()
    {
        // 1. Проверка только реально поднятых (Up) VPN/TUN/TAP адаптеров с рабочим IPv4-адресом
        try
        {
            foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (desc.Contains("teredo") || desc.Contains("isatap") || desc.Contains("6to4") || desc.Contains("loopback"))
                    continue;

                bool looksLikeVpn =
                    ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel ||
                    ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ppp ||
                    desc.Contains("wireguard") || desc.Contains("openvpn") || desc.Contains("tap-") ||
                    desc.Contains("wintun") || desc.Contains("tun") || desc.Contains("vpn") ||
                    desc.Contains("radmin") || desc.Contains("zerotier") || desc.Contains("hamachi") ||
                    desc.Contains("nekoray") || desc.Contains("nekobox") || desc.Contains("v2ray") ||
                    desc.Contains("clash") || desc.Contains("amnezia") || desc.Contains("sing-box") ||
                    desc.Contains("outline") || desc.Contains("warp") || desc.Contains("proton") ||
                    desc.Contains("windscribe") || desc.Contains("mullvad") || desc.Contains("nordlynx");

                if (!looksLikeVpn) continue;

                // Убеждаемся, что интерфейсу выдан реальный IPv4-адрес (когда VPN отключён, адреса нет или он 169.254.x.x)
                foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ip in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        byte[] b = ip.Address.GetAddressBytes();
                        if (b[0] != 127 && !(b[0] == 169 && b[1] == 254))
                            return ni.Name;
                    }
                }
            }
        }
        catch { }

        // 2. Проверка включённого системного прокси Windows (для SOCKS5/HTTP VPN без TUN-адаптера)
        try
        {
            object proxyEnabled = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable", 0);
            if (proxyEnabled != null && Convert.ToInt32(proxyEnabled) == 1)
            {
                string proxySrv = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyServer", "") as string;
                if (!string.IsNullOrWhiteSpace(proxySrv))
                    return "Прокси (" + proxySrv + ")";
            }
        }
        catch { }

        return "";
    }

    // Проверка доступности HTTPS до steampowered.com. Это НЕ тест Steam Datagram Relay
    // (Valve P2P): доступный сайт ничего не говорит о UDP-маршруте, поэтому результат
    // нельзя подавать пользователю как «Steam SDR: OK» (аудит, находка 2). Число —
    // полный цикл HTTPS-запроса (DNS + TLS + ответ), а не пинг P2P.
    public static bool CheckSteamWebReachable(out int pingMs)
    {
        pingMs = -1;
        try
        {
            WorkshopBrowser.EnableTls12();
            Stopwatch sw = Stopwatch.StartNew();
            System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://steampowered.com");
            req.Method = "GET";
            req.Timeout = 2500;
            using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
            {
                sw.Stop();
                pingMs = (int)sw.ElapsedMilliseconds;
                return ((int)resp.StatusCode == 200);
            }
        }
        catch { return false; }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SteamAPI_InitFlatDelegate(IntPtr pOutErrMsg);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void AddRequestLobbyListDistanceFilterDelegate(IntPtr self, int eLobbyDistanceFilter);

    // Один скан за раз: SteamAPI_Init/Shutdown — процесс-глобальные операции, а окно
    // можно закрыть и открыть заново, пока прошлый скан ещё идёт. Два Init/Shutdown
    // наперегонки роняли и список лобби, и загрузку ливреи из Workshop (тот же
    // steam_api64.dll в том же процессе).
    private static readonly object steamLock = new object();

    public static List<VtolLobbyInfo> FetchPublicLobbies(string gameRoot, out string networkDiagnostic, out bool steamAnswered)
    {
        // Ждём завершения предыдущего скана: он может идти до ~20 с (ждём ответа
        // Steam, а не фиксированные 3,5 с, как раньше), поэтому и окно ожидания
        // выросло с 8 до 25 с. Повторное открытие окна во время скана получает
        // результат первого запроса после его завершения.
        if (!Monitor.TryEnter(steamLock, 25000))
        {
            networkDiagnostic = "⚠ Сканирование лобби уже идёт";
            steamAnswered = false;
            AppLogger.Log("LOBBY", "Скан пропущен: предыдущий запрос не завершился за 25 с");
            return new List<VtolLobbyInfo>();
        }
        try
        {
            return FetchPublicLobbiesCore(gameRoot, out networkDiagnostic, out steamAnswered);
        }
        finally
        {
            Monitor.Exit(steamLock);
        }
    }

    private static List<VtolLobbyInfo> FetchPublicLobbiesCore(string gameRoot, out string networkDiagnostic, out bool steamAnswered)
    {
        AppLogger.Log("LOBBY", "=== Старт сканирования публичных лобби VTOL VR (Flat API) ===");
        List<VtolLobbyInfo> result = new List<VtolLobbyInfo>();
        networkDiagnostic = "";
        steamAnswered = false;

        // Диагностический режим (--ui-probe и CLI из §6 AGENTS.md) не должен трогать
        // Steam: раньше проба вёрстки этого окна выполняла реальные HTTPS-запросы.
        if (AppState.DiagnosticMode)
        {
            networkDiagnostic = "Диагностический режим: сканирование лобби не выполняется";
            return result;
        }

        // Дешёвые проверки — до сетевых проб: раньше HTTPS-запрос и перебор сетевых
        // адаптеров шли первыми, и при закрытом Steam пользователь ждал до 2,5 с,
        // прежде чем увидеть «Клиент Steam не запущен».
        if (Process.GetProcessesByName("steam").Length == 0)
            throw new Exception("Клиент Steam не запущен. Запустите Steam для получения списка лобби.");

        string vpnName = DetectActiveVpnOrTunnel();

        // Папка игры: MainWindow передаёт «родитель папки RadioMusic», и при отдельной
        // папке музыки (D:\Music) это вовсе не папка игры — раньше скан падал на
        // поиске steam_api64.dll. Уточняем папку по Steam (реестр + libraryfolders.vdf).
        gameRoot = ResolveGameRoot(gameRoot);
        string dllPath = FindSteamApiDll(gameRoot);
        if (dllPath == null)
        {
            if (string.IsNullOrEmpty(gameRoot) || !Directory.Exists(gameRoot))
                throw new Exception("Не найдена папка игры VTOL VR (укажите её в настройках).");
            throw new Exception("Библиотека steam_api64.dll не найдена в папке игры: " + gameRoot);
        }

        // Прежние значения переменных окружения запоминаем и возвращаем их, а не null:
        // в это же время те же SteamAppId/SteamGameId выставляет поток Workshop, и
        // сброс в null ломал его инициализацию.
        string prevAppId = Environment.GetEnvironmentVariable("SteamAppId");
        string prevGameId = Environment.GetEnvironmentVariable("SteamGameId");
        Environment.SetEnvironmentVariable("SteamAppId", "667970");
        Environment.SetEnvironmentVariable("SteamGameId", "667970");

        IntPtr hMod = LoadLibrary(dllPath);
        if (hMod == IntPtr.Zero)
        {
            RestoreSteamEnv(prevAppId, prevGameId);
            throw new Exception("Не удалось загрузить steam_api64.dll.");
        }

        SteamAPI_InitDelegate fnInit = GetExport<SteamAPI_InitDelegate>(hMod, "SteamAPI_Init");
        // SteamAPI_Init ищет steam_appid.txt в ТЕКУЩЕЙ папке процесса. Наша папка — папка
        // программы, а файл лежит в папке игры. В WorkshopBrowser без этого перехода Init
        // молча падал (комментарий там же), поэтому здесь делаем так же.
        bool initOk = false;
        string prevCwd = null;
        try
        {
            try { prevCwd = Directory.GetCurrentDirectory(); } catch { }
            try { Directory.SetCurrentDirectory(gameRoot); } catch { }
            initOk = fnInit();
        }
        finally
        {
            if (prevCwd != null) { try { Directory.SetCurrentDirectory(prevCwd); } catch { } }
        }
        if (!initOk)
        {
            FreeSteamModule(hMod);
            RestoreSteamEnv(prevAppId, prevGameId);
            throw new Exception("SteamAPI_Init вернул false (Steam запущен? аккаунт залогинен?).");
        }

        try
        {
            SteamAPI_RunCallbacksDelegate fnCallbacks = GetExport<SteamAPI_RunCallbacksDelegate>(hMod, "SteamAPI_RunCallbacks");

            // ISteamUtils нужен, чтобы ЧЕСТНО ждать ответа Steam (IsAPICallCompleted),
            // а не фиксированные 3,5 с. Отсутствие экспортов — не ошибка: ждём тогда
            // по резервному сигналу (заполнению кэша лобби у клиента).
            IntPtr utilsPtr = IntPtr.Zero;
            Flat_UtilsIsAPICallCompleted fnIsDone = null;
            Flat_UtilsGetAPICallResult fnGetRes = null;
            try
            {
                string utilsVer;
                utilsPtr = ResolveFlatInterface(hMod, "SteamAPI_SteamUtils_v", new string[] { "010", "009", "008" }, out utilsVer);
                fnIsDone = GetExport<Flat_UtilsIsAPICallCompleted>(hMod, "SteamAPI_ISteamUtils_IsAPICallCompleted");
                fnGetRes = GetExport<Flat_UtilsGetAPICallResult>(hMod, "SteamAPI_ISteamUtils_GetAPICallResult");
                AppLogger.Log("LOBBY", "ISteamUtils " + utilsVer + " получен — ждём завершения вызова по IsAPICallCompleted");
            }
            catch (Exception exUtils)
            {
                AppLogger.Log("LOBBY", "ISteamUtils недоступен (" + exUtils.Message + ") — ждём заполнения кэша лобби");
            }

            // HTTPS-проба до steampowered.com нужна только тексту баннера, поэтому
            // гоняем её ПАРАЛЛЕЛЬНО ожиданию ответа Steam: раньше она шла синхронно
            // до Init и гарантированно добавляла к каждому скану до 2,5 с.
            bool webOk = false;
            int relayPing = -1;
            ManualResetEvent webDone = new ManualResetEvent(false);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { webOk = CheckSteamWebReachable(out relayPing); }
                catch { webOk = false; relayPing = -1; }
                finally { try { webDone.Set(); } catch { } }
            });

            try
            {
            string mmVer;
            IntPtr mmPtr = ResolveFlatInterface(hMod, "SteamAPI_SteamMatchmaking_v", new string[] { "009", "008", "010" }, out mmVer);
            if (mmPtr == IntPtr.Zero) throw new Exception("ISteamMatchmaking вернул null.");
            AppLogger.Log("LOBBY", "ISteamMatchmaking " + mmVer + " получен");

        Flat_RequestLobbyList fnReqList = GetExport<Flat_RequestLobbyList>(hMod, "SteamAPI_ISteamMatchmaking_RequestLobbyList");
        Flat_GetLobbyByIndex fnGetLobby = GetExport<Flat_GetLobbyByIndex>(hMod, "SteamAPI_ISteamMatchmaking_GetLobbyByIndex");
        Flat_GetNumLobbyMembers fnNumMembers = GetExport<Flat_GetNumLobbyMembers>(hMod, "SteamAPI_ISteamMatchmaking_GetNumLobbyMembers");
        Flat_GetLobbyMemberLimit fnMemberLimit = GetExport<Flat_GetLobbyMemberLimit>(hMod, "SteamAPI_ISteamMatchmaking_GetLobbyMemberLimit");
        Flat_GetLobbyDataCount fnDataCount = GetExport<Flat_GetLobbyDataCount>(hMod, "SteamAPI_ISteamMatchmaking_GetLobbyDataCount");
        Flat_GetLobbyDataByIndex fnDataByIdx = GetExport<Flat_GetLobbyDataByIndex>(hMod, "SteamAPI_ISteamMatchmaking_GetLobbyDataByIndex");

        try
        {
            Flat_AddRequestLobbyListDistanceFilter fnDist = GetExport<Flat_AddRequestLobbyListDistanceFilter>(hMod, "SteamAPI_ISteamMatchmaking_AddRequestLobbyListDistanceFilter");
            Flat_AddRequestLobbyListResultCountFilter fnCount = GetExport<Flat_AddRequestLobbyListResultCountFilter>(hMod, "SteamAPI_ISteamMatchmaking_AddRequestLobbyListResultCountFilter");
            fnDist(mmPtr, 3); // 3 = k_ELobbyDistanceFilterWorldwide (все серверы мира)
            fnCount(mmPtr, 100);
        }
        catch (Exception exF) { AppLogger.Log("LOBBY", "Фильтр дистанции пропущен: " + exF.Message); }

        ulong callHandle = fnReqList(mmPtr);
        AppLogger.Log("LOBBY", "Flat RequestLobbyList() -> SteamAPICall_t=" + callHandle);
        // Ноль вместо хендла = Steam не принял запрос: список заведомо пуст, и «Серверов: 0»
        // нельзя показывать как «никто не играет». Проверка GetLobby(0)==0 для этого не
        // годится: при пустом (но живом) мире Steam тоже возвращает 0, и получался бы
        // ложный «Steam молчит» у каждого, кто просто не нашёл серверов.
        if (callHandle == 0)
        {
            AppLogger.Log("LOBBY", "Steam не принял запрос — без ожидания ответа");
        }

        // === КЛЮЧЕВОЕ МЕСТО: ожидание самого факта ответа Steam, а не фиксированные
        // 3,5 с. Раньше сканер спал 3,5 с и читал кэш: при медленном маршруте до
        // сервера лобби (VPN, прямое подключение с плохой трассой) ответ приходил
        // позже — и окно честно рисовало «Серверов нет», что пользователь читал
        // как «нет соединения со Steam» (жалоба 01.12: не работает ни через VPN,
        // ни напрямую). Теперь ждём завершения вызова через ISteamUtils::
        // IsAPICallCompleted — до 20 с, обычно 1–3 с, выходим сразу по ответу.
        const int waitBudgetMs = 20000;
        bool callDone = (callHandle == 0);
        bool callFailed = false;
        int matchedCount = -1;
        if (callHandle != 0)
        {
            Stopwatch swWait = Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < waitBudgetMs)
            {
                fnCallbacks();
                if (fnIsDone != null && utilsPtr != IntPtr.Zero)
                {
                    bool reqFailed;
                    if (fnIsDone(utilsPtr, callHandle, out reqFailed))
                    {
                        callDone = true;
                        callFailed = reqFailed;
                        break;
                    }
                    // Страховка: если IsAPICallCompleted по какой-то причине молчит,
                    // но кэш списка у клиента уже заполнен — выходим и по этому сигналу.
                    if (fnGetLobby(mmPtr, 0) != 0) { callDone = true; break; }
                }
                else
                {
                    // Резервный сигнал без ISteamUtils: клиент Steam кэширует список
                    // у себя, GetLobbyByIndex(0) отвечает ненулём, как только он готов.
                    if (fnGetLobby(mmPtr, 0) != 0) { callDone = true; break; }
                }
                Thread.Sleep(100);
            }
            swWait.Stop();
            AppLogger.Log("LOBBY", string.Format("Ожидание ответа Steam: {0} мс (завершён={1}, ошибка={2}, лимит {3} с)",
                swWait.ElapsedMilliseconds, callDone, callFailed, waitBudgetMs / 1000));

            if (callDone && !callFailed && fnGetRes != null && utilsPtr != IntPtr.Zero)
            {
                // LobbyMatchList_t { uint32 m_nLobbiesMatching }, k_iCallback = 510.
                // Раньше здесь стояло 513 (это LobbyCreated_t): GetAPICallResult
                // отвечал «не тот тип», число совпадений никогда не читалось, и в
                // логе всегда было «не отдал LobbyMatchList_t» (замер 01.12:
                // cb=510 -> ok, cb=513 -> fail). Результат не обязателен (число
                // можно снять и GetLobbyByIndex до нуля) — но он даёт точное
                // «сколько совпало» и честное «0» в логе.
                IntPtr resBuf = Marshal.AllocHGlobal(16);
                try
                {
                    bool resBad;
                    if (fnGetRes(utilsPtr, callHandle, resBuf, 4, 510, out resBad))
                    {
                        matchedCount = Marshal.ReadInt32(resBuf);
                        AppLogger.Log("LOBBY", "LobbyMatchList_t: совпало лобби по запросу = " + matchedCount);
                    }
                    else
                    {
                        AppLogger.Log("LOBBY", "GetAPICallResult не отдал LobbyMatchList_t — считаем по GetLobbyByIndex");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(resBuf);
                }
            }
        }

        int foundCount = 0;
        // Верхняя граница перебора — постоянная, как в рабочей версии 25.11:
        // раньше здесь стояло Math.Min(matchedCount, 100), и список обрезался по
        // счётчику из колбэка. Счётчик — вспомогательная величина для текста
        // баннера; если он вдруг меньше реального числа лобби в кэше клиента
        // (или не прочитан), таблица теряла серверы. Реальный конец списка и так
        // определяется нулём от GetLobbyByIndex.
        const int lobbyScanLimit = 100;
        for (int i = 0; i < lobbyScanLimit; i++)
        {
            ulong lobbyId = fnGetLobby(mmPtr, i);
            if (lobbyId == 0) break;
            foundCount++;

            VtolLobbyInfo info = new VtolLobbyInfo();
            info.LobbyId = lobbyId;
            info.Members = fnNumMembers(mmPtr, lobbyId);
            info.MaxMembers = fnMemberLimit(mmPtr, lobbyId);

            int dCount = fnDataCount(mmPtr, lobbyId);
            IntPtr keyBuf = Marshal.AllocHGlobal(512);
            IntPtr valBuf = Marshal.AllocHGlobal(2048);
            try
            {
                for (int k = 0; k < dCount; k++)
                {
                    Marshal.WriteByte(keyBuf, 0, 0);
                    Marshal.WriteByte(valBuf, 0, 0);
                    if (fnDataByIdx(mmPtr, lobbyId, k, keyBuf, 512, valBuf, 2048))
                    {
                        string kStr = Marshal.PtrToStringAnsi(keyBuf) ?? "";
                        string vStr = Marshal.PtrToStringAnsi(valBuf) ?? "";
                        // Если строка в UTF-8 (например, кириллица в названии сервера)
                        byte[] rawValBytes = new byte[2048];
                        Marshal.Copy(valBuf, rawValBytes, 0, 2048);
                        int zeroIdx = Array.IndexOf(rawValBytes, (byte)0);
                        if (zeroIdx > 0) vStr = Encoding.UTF8.GetString(rawValBytes, 0, zeroIdx);

                        if (!string.IsNullOrEmpty(kStr))
                            info.RawData[kStr] = vStr;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(keyBuf);
                Marshal.FreeHGlobal(valBuf);
            }

            if (!rawKeysDumped)
            {
                AppLogger.Log("LOBBY_META", string.Format("Лобби #{0}: dCount={1}, RawData.Count={2}", lobbyId, dCount, info.RawData.Count));
                if (info.RawData.Count > 0)
                {
                    rawKeysDumped = true;
                    List<string> kvLog = new List<string>();
                    foreach (KeyValuePair<string, string> kv in info.RawData) kvLog.Add(kv.Key + "=" + kv.Value);
                    AppLogger.Log("LOBBY_META", "Ключи метаданных: " + string.Join(" | ", kvLog.ToArray()));
                }
            }

            // Без метаданных показываем текст, а не сырой SteamID64 «Lobby #1097752…»:
            // это идентификатор, а не название сервера, и он обрезался многоточием.
            info.Name = PickLobbyField(info.RawData, "lName", "name", "lobbyName", "serverName");
            if (string.IsNullOrEmpty(info.Name)) info.Name = "Лобби без названия";

            info.Mission = PickLobbyField(info.RawData, "scn", "mission", "scenario", "campaign", "map");
            if (string.IsNullOrEmpty(info.Mission)) info.Mission = "не указана";

            string rawState = PickLobbyField(info.RawData, "gState", "state", "status", "missionState");
            info.State = NormalizeLobbyState(rawState);

            // В VTOL VR pwh="1" или "" означает открытое лобби без пароля; при наличии пароля в pwh лежит его хеш (длина > 4)
            string pwHash = PickLobbyField(info.RawData, "pwh", "pw", "password", "hasPassword");
            info.HasPassword = (!string.IsNullOrEmpty(pwHash) && pwHash != "1" && pwHash != "0" &&
                                !pwHash.Equals("false", StringComparison.OrdinalIgnoreCase) && pwHash.Length > 3);

            // Пропускаем неинициализированные комнаты (если lReady == "0")
            string lReady = PickLobbyField(info.RawData, "lReady");
            if (lReady == "0") continue;


            string maxPStr = PickLobbyField(info.RawData, "maxP", "spaces");
            int parsedMaxP;
            if (info.MaxMembers <= 0 && int.TryParse(maxPStr, out parsedMaxP))
                info.MaxMembers = parsedMaxP;


            // Сетевая доступность (HTTPS до steampowered.com) — НЕ признак недоступности
            // конкретного лобби: список только что получен по сети, и раньше из-за этого
            // все строки красились как «✖ Нет связи со Steam Relay» (аудит, находки 2 и 12).
            // «Сервер заполнен» — тоже не предупреждение о доступности: раскраску по
            // полноте уже делает ApplyFilter через isFull.
            if (!string.IsNullOrEmpty(vpnName)) { info.IsReachableWarning = true; info.ConnectHint = "⚠ Активен VPN (возможен таймаут P2P)"; }
            else if (info.MaxMembers > 0 && info.Members >= info.MaxMembers) { info.IsReachableWarning = false; info.ConnectHint = "Сервер заполнен"; }
            else if (info.HasPassword) { info.IsReachableWarning = false; info.ConnectHint = "🔒 Пароль | ✔ Готов"; }
            else { info.IsReachableWarning = false; info.ConnectHint = "✔ Готов к подключению"; }

            result.Add(info);
        }

            // Считаем именно отданные строки: foundCount включает лобби-«заготовки»
            // (lReady=0), которые отбрасываются ниже, и лог расходился с таблицей.
            AppLogger.Log("LOBBY", string.Format("Итого получено настоящих лобби: {0} (отброшено неготовых: {1})", result.Count, foundCount - result.Count));

            // Баннеру нужна HTTPS-проба: список уже готов, ждём её остаток.
            webDone.WaitOne(4000);

            // === Честная диагностика ответа Steam ============================
            // Раньше любой пустой список рисовался как «Серверов не найдено —
            // проверьте Steam и игру», и пользователь не мог отличить «никто
            // не играет» от «нет связи». Статус строим из факта ответа Steam,
            // а не из размера списка: в честном «0 лобби» Steam ОТВЕТИЛ, и это
            // нормальное состояние, а не ошибка связи.
            //
            // Отдельный случай — Steam запущен, но НЕ авторизован (автономный
            // режим или «Rate Limit Exceeded» при входе). Такой клиент отвечает
            // на RequestLobbyList пустым списком, и окно показывало «лобби нет»,
            // хотя настоящая причина — нет входа в Steam (замер 01.12:
            // loggedOn=False, personaState=Offline при живом клиенте).
            bool steamLoggedOn = true;
            try
            {
                string userVer;
                IntPtr userPtr = ResolveFlatInterface(hMod, "SteamAPI_SteamUser_v", new string[] { "023", "022", "021", "020" }, out userVer);
                if (userPtr != IntPtr.Zero)
                {
                    Flat_UserLoggedOn fnLoggedOn = GetExport<Flat_UserLoggedOn>(hMod, "SteamAPI_ISteamUser_BLoggedOn");
                    steamLoggedOn = fnLoggedOn(userPtr);
                    AppLogger.Log("LOBBY", "Вход в Steam: loggedOn=" + steamLoggedOn + " (ISteamUser " + userVer + ")");
                }
            }
            catch (Exception exUser)
            {
                // Нет экспорта ISteamUser — не ошибка: диагностика просто опускается.
                AppLogger.Log("LOBBY", "ISteamUser недоступен: " + exUser.Message);
            }

            string lobbyStatus;
            if (callHandle == 0)
                lobbyStatus = "⚠ Steam не принял запрос списка лобби (RequestLobbyList вернул 0)";
            else if (!callDone)
                lobbyStatus = "⚠ Steam не ответил за " + (waitBudgetMs / 1000) + " с — соединения с сервером списка лобби нет";
            else if (callFailed)
                lobbyStatus = "⚠ Steam вернул ошибку списка лобби (соединение прервано)";
            else if (!steamLoggedOn)
                lobbyStatus = "⚠ Steam-клиент не авторизован (вход не выполнен) — публичный список лобби пуст";
            else if (matchedCount == 0)
                lobbyStatus = "Steam на связи: открытых публичных лобби сейчас нет";
            else
                lobbyStatus = "Steam на связи: найдено лобби " + (matchedCount > 0 ? matchedCount.ToString() : result.Count.ToString());

            // «Ответил» = ответил И авторизован: иначе сводка в окне писала бы
            // «открытых лобби нет», хотя список пуст из-за отсутствия входа.
            steamAnswered = (callHandle != 0 && callDone && !callFailed && steamLoggedOn);

            string vpnPart = string.IsNullOrEmpty(vpnName)
                ? "Прямое подключение"
                : "⚠ Активен VPN/туннель [" + vpnName + "]";
            networkDiagnostic = lobbyStatus + " | " + vpnPart +
                " | HTTPS до steampowered.com: " + (webOk ? ("доступен, " + relayPing + " мс") : "недоступен");

            AppLogger.Log("LOBBY", "Диагностика для окна: " + networkDiagnostic);
            return result;
            }
            finally
            {
                // Если скан упал на полпути, не бросаем фоновую HTTPS-пробу:
                // дождёмся её (не дольше 4 с) и закроем событие.
                webDone.WaitOne(4000);
                webDone.Close();
            }
        }
        finally
        {
            try
            {
                IntPtr pShut = GetProcAddress(hMod, "SteamAPI_Shutdown");
                if (pShut != IntPtr.Zero)
                {
                    SteamAPI_ShutdownDelegate fnShut = (SteamAPI_ShutdownDelegate)Marshal.GetDelegateForFunctionPointer(pShut, typeof(SteamAPI_ShutdownDelegate));
                    fnShut();
                }
            }
            catch { }
            // Модуль освобождаем только ПОСЛЕ Shutdown: иначе выгрузка идёт из состояния
            // «Init прошёл», и Steamworks остаётся в неопределённом виде (см. WorkshopBrowser).
            FreeSteamModule(hMod);
            RestoreSteamEnv(prevAppId, prevGameId);
        }
    }

    // Возврат окружения к прежним значениям (null = переменной не было).
    private static void RestoreSteamEnv(string prevAppId, string prevGameId)
    {
        try { Environment.SetEnvironmentVariable("SteamAppId", prevAppId); } catch { }
        try { Environment.SetEnvironmentVariable("SteamGameId", prevGameId); } catch { }
    }

    private static void FreeSteamModule(IntPtr hMod)
    {
        if (hMod == IntPtr.Zero) return;
        try { FreeLibrary(hMod); } catch { }
    }

    // Поиск steam_api64.dll в папке игры (обе раскладки Plugins, как в WorkshopBrowser).
    private static string FindSteamApiDll(string gameRoot)
    {
        if (string.IsNullOrEmpty(gameRoot) || !Directory.Exists(gameRoot)) return null;
        string p = Path.Combine(gameRoot, @"VTOLVR_Data\Plugins\x86_64\steam_api64.dll");
        if (File.Exists(p)) return p;
        p = Path.Combine(gameRoot, @"VTOLVR_Data\Plugins\steam_api64.dll");
        return File.Exists(p) ? p : null;
    }

    // Уточнение папки игры по Steam: SteamPath из реестра + steamapps\libraryfolders.vdf.
    // Только чтение реестра и файлов — новой сетевой активности здесь нет.
    private static string ResolveGameRoot(string gameRoot)
    {
        if (FindSteamApiDll(gameRoot) != null) return gameRoot;

        List<string> candidates = new List<string>();
        try
        {
            string steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "") as string;
            steamPath = string.IsNullOrEmpty(steamPath) ? "" : steamPath.Replace('/', '\\');
            if (steamPath.Length > 0)
            {
                candidates.Add(Path.Combine(steamPath, @"steamapps\common\VTOL VR"));
                string libVdf = Path.Combine(steamPath, @"steamapps\libraryfolders.vdf");
                if (File.Exists(libVdf))
                {
                    string libText = File.ReadAllText(libVdf, Encoding.UTF8);
                    foreach (Match m in Regex.Matches(libText, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string libPath = m.Groups[1].Value.Replace("\\\\", "\\");
                        candidates.Add(Path.Combine(libPath, @"steamapps\common\VTOL VR"));
                    }
                }
            }
        }
        catch { }

        foreach (string dir in candidates)
        {
            if (FindSteamApiDll(dir) != null)
            {
                AppLogger.Log("LOBBY", "Папка игры определена по Steam: " + dir);
                return dir;
            }
        }
        return gameRoot;
    }

    private static string PickLobbyField(Dictionary<string, string> dict, params string[] keys)
    {
        foreach (string k in keys) { string v; if (dict.TryGetValue(k, out v) && !string.IsNullOrEmpty(v)) return v.Trim(); }
        return "";
    }

    private static string NormalizeLobbyState(string raw)
    {
        // Одно состояние — одно название: раньше пустая строка давала «Брифинг / Лобби»,
        // а явный «0» — «Брифинг», и в одном столбце стояли два ярлыка одного статуса.
        if (string.IsNullOrEmpty(raw)) return "Брифинг";
        string s = raw.ToLowerInvariant();
        if (s == "1" || s == "true" || s.Contains("mission") || s.Contains("flight") || s.Contains("playing") || s.Contains("ingame") || s.Contains("active")) return "В миссии";
        if (s.Contains("debrief") || s.Contains("end") || s.Contains("result")) return "Дебрифинг";
        if (s == "0" || s == "false" || s.Contains("brief") || s.Contains("lobby") || s.Contains("wait")) return "Брифинг";
        return raw;
    }

    // ---------------------------------------------------------------------
    // Диагностический прогон для CLI-режима --lobby-scan (§6 AGENTS.md): тот
    // же путь, что у окна «СЕРВЕРЫ», плюс подробный отчёт — ответил ли Steam,
    // за сколько, полный дамп метаданных каждого лобби. Это и есть тест
    // браузера серверов без GUI; сеть — только уже существующая активность
    // (Steam Matchmaking), новой скрытой активности нет (§2.12).
    // ---------------------------------------------------------------------
    public static string RunDiagnosticScan(string gameRoot, out bool steamAnswered)
    {
        Stopwatch sw = Stopwatch.StartNew();
        string diag = "";
        List<VtolLobbyInfo> lobbies = null;
        string failMsg = null;
        steamAnswered = false;
        try
        {
            lobbies = FetchPublicLobbies(gameRoot, out diag, out steamAnswered);
        }
        catch (Exception ex)
        {
            steamAnswered = false;
            failMsg = ex.Message + Environment.NewLine + ex.ToString();
        }
        sw.Stop();

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("VTOL QoL — скан публичных лобби VTOL VR (Steam Matchmaking)");
        sb.AppendLine("Дата:          " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("Папка игры:    " + (string.IsNullOrEmpty(gameRoot) ? "<не задана — ищем по Steam>" : gameRoot));
        sb.AppendLine("Диагностика:   " + (string.IsNullOrEmpty(diag) ? "<нет>" : diag));
        sb.AppendLine("Steam ответил: " + (steamAnswered ? "ДА" : "НЕТ"));
        sb.AppendLine("Лобби:         " + (lobbies == null ? "—" : lobbies.Count.ToString()));
        sb.AppendLine("Затрачено:     " + sw.ElapsedMilliseconds + " мс");
        if (!string.IsNullOrEmpty(failMsg))
        {
            sb.AppendLine();
            sb.AppendLine("ОШИБКА: " + failMsg);
        }
        if (lobbies != null)
        {
            for (int i = 0; i < lobbies.Count; i++)
            {
                VtolLobbyInfo l = lobbies[i];
                sb.AppendLine();
                sb.AppendLine("# " + (i + 1) + ": " + l.Name);
                sb.AppendLine("    LobbyId:   " + l.LobbyId);
                sb.AppendLine("    Игроки:    " + l.Members + " / " + l.MaxMembers + (l.HasPassword ? "   [пароль]" : ""));
                sb.AppendLine("    Миссия:    " + l.Mission);
                sb.AppendLine("    Статус:    " + l.State);
                sb.AppendLine("    Подсказка: " + l.ConnectHint);
                if (l.RawData.Count > 0)
                {
                    List<string> kv = new List<string>();
                    foreach (KeyValuePair<string, string> e in l.RawData) kv.Add(e.Key + "=" + e.Value);
                    sb.AppendLine("    Метаданные: " + string.Join(" | ", kv.ToArray()));
                }
            }
        }
        return sb.ToString();
    }
}

