//============================================================================
//   Module:       Yandex Music Control
//   Description:  Play/Pause через Chrome DevTools Protocol (CDP)
//   Author:     NuboHeimer (https://twitch.tv/NuboHeimer)
//   Email:      NuboHeimer@yandex.ru
//   WebSite:    https://nuboheimer.ru
//   Version:      1.0.1
//============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

// Содержит публичные методы для вызова из Streamer.bot
public class CPHInline
{
    private Logger _logger;
    private Logger Logger => _logger ??= new Logger(CPH, "[YandexMusicControl]: ");

    /// <summary>Вызывается при старте Streamer.bot, если Action с триггером Application Startup вызывает Init. Регистрирует кастомные триггеры и подхватывает воспроизведение, если музыка уже играет.</summary>
    public void Init()
    {
        RegisterYandexMusicTriggers();
        YandexMusicControlInternal.TryResumeTrackInfoIfPlaying(CPH);
    }

    /// <summary>Зарегистрировать кастомные триггеры в Streamer.bot (Custom → Yandex Music).</summary>
    public bool RegisterYandexMusicTriggers()
    {
        return ErrorHandler(() =>
        {
            var category = new[] { "Yandex Music" };
            CPH.RegisterCustomTrigger("YM Play", YandexMusicControlInternal.EventPlay, category);
            CPH.RegisterCustomTrigger("YM Pause", YandexMusicControlInternal.EventPause, category);
            CPH.RegisterCustomTrigger("YM Track Changed", YandexMusicControlInternal.EventTrackChanged, category);
            CPH.RegisterCustomTrigger("YM Like", YandexMusicControlInternal.EventLike, category);
            CPH.RegisterCustomTrigger("YM Dislike", YandexMusicControlInternal.EventDislike, category);
            CPH.RegisterCustomTrigger("YM Sequential", YandexMusicControlInternal.EventSequential, category);
            CPH.RegisterCustomTrigger("YM Random", YandexMusicControlInternal.EventRandom, category);
            Logger.Info("Кастомные триггеры Yandex Music зарегистрированы (Custom → Yandex Music)");
            return true;
        });
    }

    public bool Play()
    {
        return ErrorHandler(() =>
        {
            var result = YandexMusicControlInternal.Play(CPH);
            if (result)
            {
                YandexMusicControlInternal.StartTrackInfoPolling(CPH);
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventPlay, false);
            }
            return result;
        });
    }

    public bool Pause()
    {
        return ErrorHandler(() =>
        {
            YandexMusicControlInternal.StopTrackInfoPolling();
            var result = YandexMusicControlInternal.Pause(CPH);
            if (result)
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventPause, false);
            return result;
        });
    }

    public bool NextTrack()
    {
        return ErrorHandler(() => YandexMusicControlInternal.NextTrack(CPH));
    }

    public bool PreviousTrack()
    {
        return ErrorHandler(() => YandexMusicControlInternal.PreviousTrack(CPH));
    }

    public bool Like()
    {
        return ErrorHandler(() =>
        {
            var result = YandexMusicControlInternal.Like(CPH);
            if (result)
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventLike, false);
            return result;
        });
    }

    public bool Dislike()
    {
        return ErrorHandler(() =>
        {
            var result = YandexMusicControlInternal.Dislike(CPH);
            if (result)
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventDislike, false);
            return result;
        });
    }

    /// <summary>Включить воспроизведение подряд (выключить случайный порядок). Клик только если сейчас включён shuffle.</summary>
    public bool SetSequential()
    {
        return ErrorHandler(() =>
        {
            var result = YandexMusicControlInternal.SetSequential(CPH);
            if (result)
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventSequential, false);
            return result;
        });
    }

    /// <summary>Включить случайный порядок. Клик только если сейчас выключен shuffle.</summary>
    public bool SetRandom()
    {
        return ErrorHandler(() =>
        {
            var result = YandexMusicControlInternal.SetRandom(CPH);
            if (result)
                CPH.TriggerCodeEvent(YandexMusicControlInternal.EventRandom, false);
            return result;
        });
    }

    public bool GetTrackInfo()
    {
        return ErrorHandler(() =>
        {
            return YandexMusicControlInternal.GetTrackInfo(CPH);
        });
    }

    private bool ErrorHandler(Func<bool> action)
    {
        try
        {
            return action();
        }
        catch (Exception e)
        {
            Logger.Error("Error", e.Message);
            return false;
        }
    }
}

public class YandexMusicControlInternal
{
    private const string LogPrefix = "[YandexMusicControl]: ";
    private const int CDP_PORT = 9222;

    /// <summary>Имена событий для RegisterCustomTrigger и TriggerCodeEvent.</summary>
    public const string EventPlay = "ym_play";
    public const string EventPause = "ym_pause";
    public const string EventTrackChanged = "ym_track_changed";
    public const string EventLike = "ym_like";
    public const string EventDislike = "ym_dislike";
    public const string EventSequential = "ym_sequential";
    public const string EventRandom = "ym_random";

    private const int DelayedRefreshIntervalMs = 500;
    private const int DelayedRefreshPollCount = 6;
    /// <summary>После Dislike Яндекс.Музыка сама переключает трек — опрашиваем DOM в течение этого окна.</summary>
    private const int DislikeTrackChangeRefreshTimeoutMs = 3000;
    private const int DislikeTrackChangeRefreshIntervalMs = 500;
    /// <summary>Запускать первый запрос к CDP за столько мс до конца трека, чтобы ответ успел прийти к моменту смены (RTT CDP может быть 4–10 с).</summary>
    private const int TrackEndLeadTimeMs = 10000;
    /// <summary>Если по таймеру конца трека пришёл ещё старый трек — повторять опрос через столько мс, пока не увидим смену.</summary>
    private const int NearEndRetryIntervalMs = 500;

    private static readonly object CdpLock = new object();
    private static Timer _trackInfoTimer;
    private static Timer _delayedRefreshTimer;
    private static int _delayedRefreshCount;
    private static int _delayedRefreshPollCountMax = DelayedRefreshPollCount;
    private static int _delayedRefreshIntervalMs = DelayedRefreshIntervalMs;
    private static string _lastTrackArtist;
    private static string _lastTrackTitle;
    private static IInlineInvokeProxy _cphForPolling;
    private static DateTime _trackEndTimeUtc;
    private static double _remainingMsAtPause;
    private static bool _pollingPaused;

    public static void StartTrackInfoPolling(IInlineInvokeProxy CPH)
    {
        _cphForPolling = CPH;
    }

    public static void StopTrackInfoPolling()
    {
        _pollingPaused = true;
        _delayedRefreshTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        if (_trackInfoTimer != null)
        {
            _remainingMsAtPause = Math.Max(0, (_trackEndTimeUtc - DateTime.UtcNow).TotalMilliseconds);
            _trackInfoTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>При старте Streamer.bot: если музыка уже играет, подхватывает текущий трек и запускает таймер автосмены.</summary>
    public static void TryResumeTrackInfoIfPlaying(IInlineInvokeProxy CPH)
    {
        string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl)) return;

        lock (CdpLock)
        {
            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open) return;

                    var (stateOk, isPlaying) = GetPlaybackState(ws, cts.Token);
                    if (!stateOk || !isPlaying) return;

                    var value = GetTrackInfoAndTimeFromPage(ws, cts.Token);
                    if (value == null || !(value.success ?? false)) return;

                    var artist = value.artist ?? "";
                    var title = value.title ?? "";
                    CPH.SetGlobalVar("ym_track_artist", artist, false);
                    CPH.SetGlobalVar("ym_track_title", title, false);
                    CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
                    CPH.SetGlobalVar("ym_track_current_time", value.currentTime ?? "0:00", false);
                    CPH.SetGlobalVar("ym_track_total_time", value.totalTime ?? "0:00", false);
                    CPH.SetGlobalVar("ym_track_cover_url", value.coverUrl ?? "", false);
                    CPH.SetGlobalVar("ym_track_liked", (value.liked == true) ? "1" : "0", false);
                    _lastTrackArtist = artist;
                    _lastTrackTitle = title;
                    _cphForPolling = CPH;
                    _pollingPaused = false;
                    int currentSec = ParseTimeToSeconds(value.currentTime);
                    int totalSec = ParseTimeToSeconds(value.totalTime);
                    int msToEnd = Math.Max(0, totalSec - currentSec) * 1000;
                    _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(msToEnd);
                    int timerDelay = GetTrackEndTimerDelayFromUtcMs();
                    if (_trackInfoTimer == null)
                        _trackInfoTimer = new Timer(OnTrackEndTimer, null, timerDelay, Timeout.Infinite);
                    else
                        _trackInfoTimer.Change(timerDelay, Timeout.Infinite);
                    ScheduleDelayedRefreshPolling();
                    CPH.TriggerCodeEvent(EventPlay, false);
                    new Logger(CPH, LogPrefix).Info("Подхвачено воспроизведение при старте");
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    private static void OnDelayedRefreshTimer(object _)
    {
        lock (CdpLock)
        {
            if (_cphForPolling == null) return;
            var prevArtist = _lastTrackArtist ?? "";
            var prevTitle = _lastTrackTitle ?? "";
            var data = GetTrackInfoAndTimeOnly(_cphForPolling);
            if (data == null)
            {
                _delayedRefreshCount++;
                if (_delayedRefreshCount < _delayedRefreshPollCountMax)
                    _delayedRefreshTimer?.Change(_delayedRefreshIntervalMs, Timeout.Infinite);
                return;
            }
            var remainingMs = data.Value.remainingMs;
            if (remainingMs <= 0) remainingMs = 1000;
            var artist = data.Value.artist ?? "";
            var title = data.Value.title ?? "";
            bool changed = artist != prevArtist || title != prevTitle;
            bool hadPreviousTrack = !(string.IsNullOrEmpty(prevArtist) && string.IsNullOrEmpty(prevTitle));
            if (changed)
            {
                _lastTrackArtist = artist;
                _lastTrackTitle = title;
            }
            // Всегда обновляем глобальные переменные (в том числе ym_track_current_time),
            // а событие смены трека триггерим только при реальной смене artist/title.
            SetTrackInfoGlobals(_cphForPolling, data.Value);
            if (changed && hadPreviousTrack)
                _cphForPolling.TriggerCodeEvent(EventTrackChanged, false);
            if (!_pollingPaused)
            {
                _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(remainingMs);
                _trackInfoTimer?.Change(GetTrackEndTimerDelayFromUtcMs(), Timeout.Infinite);
            }
            _delayedRefreshCount++;
            if (!changed && _delayedRefreshCount < _delayedRefreshPollCountMax)
                _delayedRefreshTimer?.Change(_delayedRefreshIntervalMs, Timeout.Infinite);
        }
    }

    private static void ScheduleDelayedRefreshPolling(int? pollCountMax = null, int? intervalMs = null)
    {
        _delayedRefreshCount = 0;
        _delayedRefreshPollCountMax = pollCountMax ?? DelayedRefreshPollCount;
        _delayedRefreshIntervalMs = intervalMs ?? DelayedRefreshIntervalMs;
        if (_delayedRefreshTimer == null)
            _delayedRefreshTimer = new Timer(OnDelayedRefreshTimer, null, _delayedRefreshIntervalMs, Timeout.Infinite);
        else
            _delayedRefreshTimer.Change(_delayedRefreshIntervalMs, Timeout.Infinite);
    }

    private static int ParseTimeToSeconds(string timeStr)
    {
        if (string.IsNullOrWhiteSpace(timeStr)) return 0;
        var parts = timeStr.Trim().Split(':');
        if (parts.Length == 2)
        {
            int m = int.TryParse(parts[0], out var min) ? min : 0;
            int s = int.TryParse(parts[1], out var sec) ? sec : 0;
            return m * 60 + s;
        }
        if (parts.Length == 3)
        {
            int h = int.TryParse(parts[0], out var hour) ? hour : 0;
            int m = int.TryParse(parts[1], out var min) ? min : 0;
            int s = int.TryParse(parts[2], out var sec) ? sec : 0;
            return h * 3600 + m * 60 + s;
        }
        return 0;
    }

    /// <summary>Задержка до срабатывания таймера смены трека: remaining минус запас на CDP, чтобы обновление не запаздывало.</summary>
    private static int GetTrackEndTimerDelayMs(int remainingMs)
    {
        return Math.Max(1000, remainingMs - TrackEndLeadTimeMs);
    }

    /// <summary>Задержка до срабатывания по абсолютному времени окончания трека — задержка не накапливается.</summary>
    private static int GetTrackEndTimerDelayFromUtcMs()
    {
        var remaining = (_trackEndTimeUtc - DateTime.UtcNow).TotalMilliseconds;
        return (int)Math.Max(1000, remaining - TrackEndLeadTimeMs);
    }

    private static void OnTrackEndTimer(object _)
    {
        lock (CdpLock)
        {
            if (_cphForPolling == null) return;
            var (remainingMs, artist, title) = GetTrackInfoAndTimeAndScheduleNext(_cphForPolling);
            var prevArtist = _lastTrackArtist ?? "";
            var prevTitle = _lastTrackTitle ?? "";
            bool trackChanged = (artist != prevArtist) || (title != prevTitle);

            if (trackChanged)
            {
                _lastTrackArtist = artist;
                _lastTrackTitle = title;
                // Триггер только при реальной смене: был предыдущий трек и новый не пустой (не ошибка CDP).
                if (!(string.IsNullOrEmpty(prevArtist) && string.IsNullOrEmpty(prevTitle))
                    && !(string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title)))
                    _cphForPolling.TriggerCodeEvent(EventTrackChanged, false);
                if (remainingMs <= 0) remainingMs = 1000;
                _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(remainingMs);
                _trackInfoTimer?.Change(GetTrackEndTimerDelayFromUtcMs(), Timeout.Infinite);
            }
            else
            {
                // Трек ещё не сменился в DOM — запрос пришёл раньше смены или DOM обновился с задержкой. Повторить опрос скоро.
                int retryDelay = Math.Min(NearEndRetryIntervalMs, Math.Max(100, remainingMs));
                _trackInfoTimer?.Change(retryDelay, Timeout.Infinite);
            }
        }
    }

    /// <summary>После смены трека (Next, Previous или Dislike): получает трек+время, сохраняет в Global, при смене вызывает YM Track Changed, при воспроизведении перезапускает таймер.</summary>
    private static void RefreshTrackInfoAndTimerAfterSeek(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct, int? delayedRefreshTimeoutMs = null)
    {
        var value = GetTrackInfoAndTimeFromPage(ws, ct);
        if (value == null || !(value.success ?? false)) return;
        var artist = value.artist ?? "";
        var title = value.title ?? "";
        bool trackChanged = (artist != (_lastTrackArtist ?? "")) || (title != (_lastTrackTitle ?? ""));
        CPH.SetGlobalVar("ym_track_artist", artist, false);
        CPH.SetGlobalVar("ym_track_title", title, false);
        CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
        CPH.SetGlobalVar("ym_track_current_time", value.currentTime ?? "0:00", false);
        CPH.SetGlobalVar("ym_track_total_time", value.totalTime ?? "0:00", false);
        CPH.SetGlobalVar("ym_track_cover_url", value.coverUrl ?? "", false);
        CPH.SetGlobalVar("ym_track_liked", (value.liked == true) ? "1" : "0", false);
        _lastTrackArtist = artist;
        _lastTrackTitle = title;
        if (trackChanged)
            CPH.TriggerCodeEvent(EventTrackChanged, false);
        int currentSec = ParseTimeToSeconds(value.currentTime);
        int totalSec = ParseTimeToSeconds(value.totalTime);
        int remainingMs = Math.Max(0, totalSec - currentSec) * 1000;
        var (stateOk, isPlaying) = GetPlaybackState(ws, ct);
        if (stateOk && isPlaying)
        {
            _cphForPolling = CPH;
            _remainingMsAtPause = 0;
            _pollingPaused = false;
            _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(remainingMs);
            int delayMs = GetTrackEndTimerDelayFromUtcMs();
            if (_trackInfoTimer == null)
                _trackInfoTimer = new Timer(OnTrackEndTimer, null, delayMs, Timeout.Infinite);
            else
                _trackInfoTimer.Change(delayMs, Timeout.Infinite);
        }
        else
        {
            if (_trackInfoTimer != null)
                _trackInfoTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (delayedRefreshTimeoutMs.HasValue)
        {
            int pollCount = Math.Max(1, delayedRefreshTimeoutMs.Value / DislikeTrackChangeRefreshIntervalMs);
            ScheduleDelayedRefreshPolling(pollCount, DislikeTrackChangeRefreshIntervalMs);
        }
        else
        {
            ScheduleDelayedRefreshPolling();
        }
    }

    /// <summary>Подключается к CDP, получает трек + время без записи в Global. Возвращает null при ошибке.</summary>
    private static (int remainingMs, string artist, string title, string currentTime, string totalTime, string coverUrl, bool liked)? GetTrackInfoAndTimeOnly(IInlineInvokeProxy CPH)
    {
        string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl)) return null;
        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open) return null;
                var value = GetTrackInfoAndTimeFromPage(ws, cts.Token);
                if (value == null || !(value.success ?? false)) return null;
                var artist = value.artist ?? "";
                var title = value.title ?? "";
                int currentSec = ParseTimeToSeconds(value.currentTime);
                int totalSec = ParseTimeToSeconds(value.totalTime);
                int remainingSec = Math.Max(0, totalSec - currentSec);
                return (remainingSec * 1000, artist, title, value.currentTime ?? "0:00", value.totalTime ?? "0:00", value.coverUrl ?? "", value.liked ?? false);
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
    }

    private static void SetTrackInfoGlobals(IInlineInvokeProxy CPH, (int remainingMs, string artist, string title, string currentTime, string totalTime, string coverUrl, bool liked) data)
    {
        var (_, artist, title, currentTime, totalTime, coverUrl, liked) = data;
        CPH.SetGlobalVar("ym_track_artist", artist, false);
        CPH.SetGlobalVar("ym_track_title", title, false);
        CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
        CPH.SetGlobalVar("ym_track_current_time", currentTime, false);
        CPH.SetGlobalVar("ym_track_total_time", totalTime, false);
        CPH.SetGlobalVar("ym_track_cover_url", coverUrl, false);
        CPH.SetGlobalVar("ym_track_liked", liked ? "1" : "0", false);
    }

    /// <summary>Подключается к CDP, получает трек + время, сохраняет в Global, возвращает (оставшиеся мс, artist, title).</summary>
    private static (int remainingMs, string artist, string title) GetTrackInfoAndTimeAndScheduleNext(IInlineInvokeProxy CPH)
    {
        string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl)) return (0, "", "");
        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open) return (0, "", "");
                var value = GetTrackInfoAndTimeFromPage(ws, cts.Token);
                if (value == null || !(value.success ?? false)) return (0, "", "");
                var artist = value.artist ?? "";
                var title = value.title ?? "";
                CPH.SetGlobalVar("ym_track_artist", artist, false);
                CPH.SetGlobalVar("ym_track_title", title, false);
                CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
                CPH.SetGlobalVar("ym_track_current_time", value.currentTime ?? "0:00", false);
                CPH.SetGlobalVar("ym_track_total_time", value.totalTime ?? "0:00", false);
                CPH.SetGlobalVar("ym_track_cover_url", value.coverUrl ?? "", false);
                CPH.SetGlobalVar("ym_track_liked", (value.liked == true) ? "1" : "0", false);
                int currentSec = ParseTimeToSeconds(value.currentTime);
                int totalSec = ParseTimeToSeconds(value.totalTime);
                int remainingSec = Math.Max(0, totalSec - currentSec);
                return (remainingSec * 1000, artist, title);
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
    }

    public static bool Play(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            _cphForPolling = CPH;
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
            if (string.IsNullOrEmpty(wsUrl))
            {
                logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
                return false;
            }

            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open)
                    {
                        logger.Error("Не удалось подключиться к WebSocket");
                        return false;
                    }
                    logger.Info("Подключение к CDP установлено");

                    var (stateOk, isPlaying) = GetPlaybackState(ws, cts.Token);
                    if (!stateOk)
                    {
                        logger.Error("Не удалось получить состояние воспроизведения");
                        return false;
                    }

                    if (_remainingMsAtPause > 0)
                    {
                        if (!isPlaying && !ExecutePlay(CPH, ws, cts.Token))
                            return false;
                        int remainingMs = (int)Math.Round(_remainingMsAtPause);
                        _remainingMsAtPause = 0;
                        _pollingPaused = false;
                        _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(remainingMs);
                        int delayMs = GetTrackEndTimerDelayFromUtcMs();
                        if (_trackInfoTimer == null)
                            _trackInfoTimer = new Timer(OnTrackEndTimer, null, delayMs, Timeout.Infinite);
                        else
                            _trackInfoTimer.Change(delayMs, Timeout.Infinite);
                        // После паузы перезапускаем отложенный опрос, чтобы обновить текущее время трека.
                        ScheduleDelayedRefreshPolling();
                        return true;
                    }

                    if (isPlaying)
                    {
                        logger.Info("Уже воспроизводится, ничего не делаем");
                    }
                    else
                    {
                        if (!ExecutePlay(CPH, ws, cts.Token))
                            return false;
                    }

                    var value = GetTrackInfoAndTimeFromPage(ws, cts.Token);
                    if (value == null || !(value.success ?? false))
                    {
                        _pollingPaused = false;
                        ScheduleDelayedRefreshPolling();
                        return true;
                    }

                    var artist = value.artist ?? "";
                    var title = value.title ?? "";
                    CPH.SetGlobalVar("ym_track_artist", artist, false);
                    CPH.SetGlobalVar("ym_track_title", title, false);
                    CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
                    CPH.SetGlobalVar("ym_track_current_time", value.currentTime ?? "0:00", false);
                    CPH.SetGlobalVar("ym_track_total_time", value.totalTime ?? "0:00", false);
                    CPH.SetGlobalVar("ym_track_cover_url", value.coverUrl ?? "", false);
                CPH.SetGlobalVar("ym_track_liked", (value.liked == true) ? "1" : "0", false);
                _lastTrackArtist = artist;
                    _lastTrackTitle = title;
                    int currentSec = ParseTimeToSeconds(value.currentTime);
                    int totalSec = ParseTimeToSeconds(value.totalTime);
                    int msToEnd = Math.Max(0, totalSec - currentSec) * 1000;
                    _pollingPaused = false;
                    _trackEndTimeUtc = DateTime.UtcNow.AddMilliseconds(msToEnd);
                    int timerDelay = GetTrackEndTimerDelayFromUtcMs();
                    if (_trackInfoTimer == null)
                        _trackInfoTimer = new Timer(OnTrackEndTimer, null, timerDelay, Timeout.Infinite);
                    else
                        _trackInfoTimer.Change(timerDelay, Timeout.Infinite);
                    ScheduleDelayedRefreshPolling();
                    return true;
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    public static bool Pause(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl))
        {
            logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
            return false;
        }

        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open)
                {
                    logger.Error("Не удалось подключиться к WebSocket");
                    return false;
                }
                logger.Info("Подключение к CDP установлено");

                var (stateOk, isPlaying) = GetPlaybackState(ws, cts.Token);
                if (!stateOk)
                {
                    logger.Error("Не удалось получить состояние воспроизведения");
                    return false;
                }

                if (!isPlaying)
                {
                    logger.Info("Уже на паузе, ничего не делаем");
                    return true;
                }

                return ExecutePause(CPH, ws, cts.Token);
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        }
    }

    public static bool NextTrack(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
            if (string.IsNullOrEmpty(wsUrl))
            {
                logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
                return false;
            }

            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open)
                    {
                        logger.Error("Не удалось подключиться к WebSocket");
                        return false;
                    }
                    logger.Info("Подключение к CDP установлено");
                    var result = ExecuteNextTrack(CPH, ws, cts.Token);
                    if (result)
                        RefreshTrackInfoAndTimerAfterSeek(CPH, ws, cts.Token);
                    return result;
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    public static bool PreviousTrack(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl))
        {
            logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
            return false;
        }

        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open)
                {
                    logger.Error("Не удалось подключиться к WebSocket");
                    return false;
                }
                logger.Info("Подключение к CDP установлено");
                var result = ExecutePreviousTrack(CPH, ws, cts.Token);
                if (result)
                    RefreshTrackInfoAndTimerAfterSeek(CPH, ws, cts.Token);
                return result;
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        }
    }

    public static bool Like(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl))
        {
            logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
            return false;
        }

        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open)
                {
                    logger.Error("Не удалось подключиться к WebSocket");
                    return false;
                }
                logger.Info("Подключение к CDP установлено");
                return ExecuteLike(CPH, ws, cts.Token);
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        }
    }

    public static bool Dislike(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);

            string wsUrl = GetCdpWebSocketUrl();
        if (string.IsNullOrEmpty(wsUrl))
        {
            logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
            return false;
        }

        using (var ws = new ClientWebSocket())
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                if (ws.State != WebSocketState.Open)
                {
                    logger.Error("Не удалось подключиться к WebSocket");
                    return false;
                }
                logger.Info("Подключение к CDP установлено");
                var result = ExecuteDislike(CPH, ws, cts.Token);
                if (result)
                    RefreshTrackInfoAndTimerAfterSeek(CPH, ws, cts.Token, DislikeTrackChangeRefreshTimeoutMs);
                return result;
            }
            finally
            {
                if (ws.State == WebSocketState.Open)
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        }
    }

    /// <summary>Включить воспроизведение подряд. Клик только если сейчас включён shuffle.</summary>
    public static bool SetSequential(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);
            string wsUrl = GetCdpWebSocketUrl();
            if (string.IsNullOrEmpty(wsUrl))
            {
                logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
                return false;
            }
            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open)
                    {
                        logger.Error("Не удалось подключиться к WebSocket");
                        return false;
                    }
                    logger.Info("Подключение к CDP установлено");
                    var (stateOk, isShuffleOn) = GetShuffleState(ws, cts.Token);
                    if (!stateOk)
                    {
                        logger.Error("Не удалось получить состояние shuffle");
                        return false;
                    }
                    if (!isShuffleOn)
                    {
                        logger.Info("Уже воспроизведение подряд, ничего не делаем");
                        return true;
                    }
                    return ExecuteShuffle(CPH, ws, cts.Token);
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    /// <summary>Включить случайный порядок. Клик только если сейчас выключен shuffle.</summary>
    public static bool SetRandom(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            var logger = new Logger(CPH, LogPrefix);
            string wsUrl = GetCdpWebSocketUrl();
            if (string.IsNullOrEmpty(wsUrl))
            {
                logger.Error("Нет подключения к CDP. Проверьте, что Яндекс.Музыка запущена с --remote-debugging-port=9222");
                return false;
            }
            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open)
                    {
                        logger.Error("Не удалось подключиться к WebSocket");
                        return false;
                    }
                    logger.Info("Подключение к CDP установлено");
                    var (stateOk, isShuffleOn) = GetShuffleState(ws, cts.Token);
                    if (!stateOk)
                    {
                        logger.Error("Не удалось получить состояние shuffle");
                        return false;
                    }
                    if (isShuffleOn)
                    {
                        logger.Info("Уже случайный порядок, ничего не делаем");
                        return true;
                    }
                    return ExecuteShuffle(CPH, ws, cts.Token);
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    public static bool GetTrackInfo(IInlineInvokeProxy CPH)
    {
        lock (CdpLock)
        {
            string wsUrl = GetCdpWebSocketUrl();
            if (string.IsNullOrEmpty(wsUrl))
                return false;

            using (var ws = new ClientWebSocket())
            {
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    if (ws.State != WebSocketState.Open)
                        return false;

                    var value = GetTrackInfoFromPage(ws, cts.Token);
                    if (value == null || !(value.success ?? false))
                        return false;

                    var artist = value.artist ?? "";
                    var title = value.title ?? "";
                    CPH.SetGlobalVar("ym_track_artist", artist, false);
                    CPH.SetGlobalVar("ym_track_title", title, false);
                    CPH.SetGlobalVar("ym_track_full", string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(title) ? "" : $"{artist} - {title}", false);
                    CPH.SetGlobalVar("ym_track_cover_url", value.coverUrl ?? "", false);
                    CPH.SetGlobalVar("ym_track_liked", (value.liked == true) ? "1" : "0", false);
                    return true;
                }
                finally
                {
                    if (ws.State == WebSocketState.Open)
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    private static string GetCdpWebSocketUrl()
    {
        try
        {
            var request = WebRequest.Create($"http://127.0.0.1:{CDP_PORT}/json");
            request.Timeout = 5000;
            request.Method = "GET";
            using (var response = request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream))
            {
                var content = reader.ReadToEnd();
                var targets = JsonConvert.DeserializeObject<List<CdpTarget>>(content);
                if (targets == null || targets.Count == 0)
                    return null;

                foreach (var target in targets)
                {
                    if (target.type == "page" && !string.IsNullOrEmpty(target.webSocketDebuggerUrl))
                        return target.webSocketDebuggerUrl;
                }
                return targets[0].webSocketDebuggerUrl;
            }
        }
        catch
        {
            return null;
        }
    }

    private static (bool success, bool isPlaying) GetPlaybackState(ClientWebSocket ws, CancellationToken ct)
    {
        var jsCode = @"
(function() {
    try {
        var pauseBtn = document.querySelector(""button.BaseSonataControlsDesktop_sonataButton__GbwFt[data-test-id='PAUSE_BUTTON']"");
        if (pauseBtn) return { success: true, isPlaying: true };
        var playBtn = document.querySelector(""button.BaseSonataControlsDesktop_sonataButton__GbwFt[data-test-id='PLAY_BUTTON']"");
        if (playBtn) return { success: true, isPlaying: false };
        var pauseSvg = document.querySelector(""svg.BaseSonataControlsDesktop_playButtonIcon__TlFqv use[xlink:href='/icons/sprite.svg#pause_filled_l']"");
        if (pauseSvg) return { success: true, isPlaying: true };
        var playSvg = document.querySelector(""svg.BaseSonataControlsDesktop_playButtonIcon__TlFqv use[xlink:href='/icons/sprite.svg#play_filled_l']"");
        if (playSvg) return { success: true, isPlaying: false };
        return { success: true, isPlaying: false };
    } catch (e) { return { success: false, isPlaying: false }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return (false, false);
        return (value.success ?? false, value.isPlaying ?? false);
    }

    private static (bool success, bool isShuffleOn) GetShuffleState(ClientWebSocket ws, CancellationToken ct)
    {
        var jsCode = @"
(function() {
    try {
        var playerBar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"") || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (!playerBar) return { success: false, isShuffleOn: false };
        function getShuffleButton() {
            var btn = playerBar.querySelector(""button[data-test-id='SHUFFLE_BUTTON']"");
            if (btn) return btn;
            btn = playerBar.querySelector(""button[data-test-id='RANDOM_BUTTON']"");
            if (btn) return btn;
            var buttons = playerBar.querySelectorAll('button');
            for (var i = 0; i < buttons.length; i++) {
                var b = buttons[i];
                var label = (b.getAttribute('aria-label') || b.getAttribute('title') || '').toLowerCase();
                if (label.indexOf('случайн') !== -1 || label.indexOf('перемеш') !== -1 || label.indexOf('порядок') !== -1 || label.indexOf('shuffle') !== -1 || label.indexOf('random') !== -1) return b;
                var use = b.querySelector('svg use');
                if (use) {
                    var href = (use.getAttribute('xlink:href') || use.getAttribute('href') || '').toLowerCase();
                    if (href.indexOf('shuffle') !== -1 || href.indexOf('random') !== -1) return b;
                }
            }
            return null;
        }
        var shuffleBtn = getShuffleButton();
        var isShuffleOn = shuffleBtn && shuffleBtn.getAttribute('aria-pressed') === 'true';
        return { success: !!shuffleBtn, isShuffleOn: isShuffleOn };
    } catch (e) { return { success: false, isShuffleOn: false }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return (false, false);
        return (value.success ?? false, value.isShuffleOn ?? false);
    }

    private static bool ExecutePlay(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var playBtn = document.querySelector(""button.BaseSonataControlsDesktop_sonataButton__GbwFt[data-test-id='PLAY_BUTTON']"");
        if (playBtn) { playBtn.click(); return { success: true, message: 'Play нажат' }; }
        var playSvg = document.querySelector(""svg.BaseSonataControlsDesktop_playButtonIcon__TlFqv use[xlink:href='/icons/sprite.svg#play_filled_l']"");
        if (playSvg) { playSvg.closest('button').click(); return { success: true, message: 'Play нажат' }; }
        return { success: false, message: 'Кнопка Play не найдена' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecutePause(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var pauseBtn = document.querySelector(""button.BaseSonataControlsDesktop_sonataButton__GbwFt[data-test-id='PAUSE_BUTTON']"");
        if (pauseBtn) { pauseBtn.click(); return { success: true, message: 'Pause нажат' }; }
        var pauseSvg = document.querySelector(""svg.BaseSonataControlsDesktop_playButtonIcon__TlFqv use[xlink:href='/icons/sprite.svg#pause_filled_l']"");
        if (pauseSvg) { pauseSvg.closest('button').click(); return { success: true, message: 'Pause нажат' }; }
        return { success: false, message: 'Кнопка Pause не найдена' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecuteNextTrack(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var btn = document.querySelector(""button[data-test-id='NEXT_TRACK_BUTTON']"");
        if (btn) { btn.click(); return { success: true, message: 'Следующий трек' }; }
        var playerBar = document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (playerBar) {
            var b = playerBar.querySelector(""button[data-test-id='NEXT_TRACK_BUTTON']"");
            if (b) { b.click(); return { success: true, message: 'Следующий трек' }; }
        }
        return { success: false, message: 'Кнопка Next не найдена' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecutePreviousTrack(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var btn = document.querySelector(""button[data-test-id='PREVIOUS_TRACK_BUTTON']"");
        if (btn) { btn.click(); return { success: true, message: 'Предыдущий трек' }; }
        var playerBar = document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (playerBar) {
            var b = playerBar.querySelector(""button[data-test-id='PREVIOUS_TRACK_BUTTON']"");
            if (b) { b.click(); return { success: true, message: 'Предыдущий трек' }; }
        }
        return { success: false, message: 'Кнопка Previous не найдена' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecuteLike(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        function getPlayerBar() {
            var bar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"");
            return bar || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        }
        function getLikeButton() {
            var playerBar = getPlayerBar();
            if (!playerBar) return null;
            var b = playerBar.querySelector(""button[data-test-id='LIKE_BUTTON']"");
            if (b) return b;
            var sonata = playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"");
            if (sonata) return sonata.querySelector(""button:last-of-type"");
            return null;
        }
        function isLiked(btn) {
            if (!btn) return false;
            if (btn.getAttribute('aria-pressed') === 'true') return true;
            var use = btn.querySelector('svg use');
            var href = use ? (use.getAttribute('xlink:href') || use.getAttribute('href') || '') : '';
            return href.indexOf('liked_xs') !== -1;
        }
        var likeBtn = getLikeButton();
        if (!likeBtn) return { success: false, message: 'Кнопка Like не найдена' };
        var wasLiked = isLiked(likeBtn);
        likeBtn.click();
        return { success: true, message: wasLiked ? 'Лайк убран' : 'Лайк' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecuteDislike(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var playerBar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"") || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (!playerBar) return { success: false, message: 'Панель плеера не найдена' };
        var b = playerBar.querySelector(""button[data-test-id='DISLIKE_BUTTON']"");
        if (b) { b.click(); return { success: true, message: 'Дизлайк' }; }
        var sonata = playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"");
        if (sonata) {
            var dislikeBtn = sonata.querySelector(""button:first-of-type"");
            if (dislikeBtn) { dislikeBtn.click(); return { success: true, message: 'Дизлайк' }; }
        }
        return { success: false, message: 'Кнопка Dislike не найдена' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static bool ExecuteShuffle(IInlineInvokeProxy CPH, ClientWebSocket ws, CancellationToken ct)
    {
        var logger = new Logger(CPH, LogPrefix);
        var jsCode = @"
(function() {
    try {
        var playerBar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"") || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (!playerBar) return { success: false, message: 'Панель плеера не найдена' };
        function getShuffleButton() {
            var btn = playerBar.querySelector(""button[data-test-id='SHUFFLE_BUTTON']"");
            if (btn) return btn;
            btn = playerBar.querySelector(""button[data-test-id='RANDOM_BUTTON']"");
            if (btn) return btn;
            var buttons = playerBar.querySelectorAll('button');
            for (var i = 0; i < buttons.length; i++) {
                var b = buttons[i];
                var label = (b.getAttribute('aria-label') || b.getAttribute('title') || '').toLowerCase();
                if (label.indexOf('случайн') !== -1 || label.indexOf('перемеш') !== -1 || label.indexOf('порядок') !== -1 || label.indexOf('shuffle') !== -1 || label.indexOf('random') !== -1) return b;
                var use = b.querySelector('svg use');
                if (use) {
                    var href = (use.getAttribute('xlink:href') || use.getAttribute('href') || '').toLowerCase();
                    if (href.indexOf('shuffle') !== -1 || href.indexOf('random') !== -1) return b;
                }
            }
            return null;
        }
        var shuffleBtn = getShuffleButton();
        if (!shuffleBtn) return { success: false, message: 'Кнопка случайный порядок не найдена' };
        var wasOn = shuffleBtn.getAttribute('aria-pressed') === 'true';
        shuffleBtn.click();
        return { success: true, message: wasOn ? 'Случайный порядок выключен' : 'Случайный порядок включён' };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        var value = SendCdpEvaluate(ws, jsCode, ct);
        if (value == null)
            return false;
        var success = value.success ?? false;
        var message = value.message ?? "";
        if (success)
            logger.Info(message);
        else
            logger.Error(message);
        return success;
    }

    private static CdpEvalValue GetTrackInfoFromPage(ClientWebSocket ws, CancellationToken ct)
    {
        var jsCode = @"
(function() {
    try {
        var playerBar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"") || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (!playerBar) return { success: false, message: 'Плеер не найден' };
        var titleEl = playerBar.querySelector(""[data-test-id='TRACK_TITLE'] .Meta_title__GGBnH"");
        var artistEl = playerBar.querySelector(""[data-test-id='SEPARATED_ARTIST_TITLE'] .Meta_artistCaption__JESZi"");
        if (!titleEl || !artistEl) return { success: false, message: 'Элементы трека не найдены' };
        var title = (titleEl.textContent || '').trim();
        var artist = (artistEl.textContent || '').trim();
        var coverUrl = '';
        var coverImg = playerBar.querySelector('img.PlayerBarDesktopWithBackgroundProgressBar_cover__MKmEt');
        if (coverImg && coverImg.src) {
            coverUrl = coverImg.src;
            if (coverUrl.indexOf('/100x100') !== -1) coverUrl = coverUrl.replace('/100x100', '/400x400');
            else if (coverUrl.indexOf('/200x200') !== -1) coverUrl = coverUrl.replace('/200x200', '/400x400');
        }
        var liked = false;
        var likeBtn = playerBar.querySelector(""button[data-test-id='LIKE_BUTTON']"");
        if (!likeBtn && playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"")) likeBtn = playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"").querySelector(""button:last-of-type"");
        if (likeBtn) {
            if (likeBtn.getAttribute('aria-pressed') === 'true') liked = true;
            else { var use = likeBtn.querySelector('svg use'); var href = use ? (use.getAttribute('xlink:href') || use.getAttribute('href') || '') : ''; if (href.indexOf('liked_xs') !== -1) liked = true; }
        }
        var shuffle = false;
        var shuffleBtn = playerBar.querySelector(""button[data-test-id='SHUFFLE_BUTTON']"") || playerBar.querySelector(""button[data-test-id='RANDOM_BUTTON']"");
        if (!shuffleBtn) {
            var buttons = playerBar.querySelectorAll('button');
            for (var i = 0; i < buttons.length; i++) {
                var b = buttons[i];
                var label = (b.getAttribute('aria-label') || b.getAttribute('title') || '').toLowerCase();
                var use = b.querySelector('svg use');
                var href = use ? (use.getAttribute('xlink:href') || use.getAttribute('href') || '').toLowerCase() : '';
                if (label.indexOf('случайн') !== -1 || label.indexOf('перемеш') !== -1 || label.indexOf('shuffle') !== -1 || href.indexOf('shuffle') !== -1 || href.indexOf('random') !== -1) { shuffleBtn = b; break; }
            }
        }
        if (shuffleBtn && shuffleBtn.getAttribute('aria-pressed') === 'true') shuffle = true;
        return { success: true, artist: artist, title: title, coverUrl: coverUrl, liked: liked, shuffle: shuffle };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        return SendCdpEvaluate(ws, jsCode, ct);
    }

    private static CdpEvalValue GetTrackInfoAndTimeFromPage(ClientWebSocket ws, CancellationToken ct)
    {
        var jsCode = @"
(function() {
    try {
        var playerBar = document.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_root__bpmwN"") || document.querySelector(""[data-test-id='PLAYERBAR_DESKTOP']"");
        if (!playerBar) return { success: false, message: 'Плеер не найден' };
        var titleEl = playerBar.querySelector(""[data-test-id='TRACK_TITLE'] .Meta_title__GGBnH"");
        var artistEl = playerBar.querySelector(""[data-test-id='SEPARATED_ARTIST_TITLE'] .Meta_artistCaption__JESZi"");
        var currentEl = playerBar.querySelector(""[data-test-id='TIMECODE_TIME_START']"");
        var totalEl = playerBar.querySelector(""[data-test-id='TIMECODE_TIME_END']"");
        if (!titleEl || !artistEl) return { success: false, message: 'Элементы трека не найдены' };
        var title = (titleEl.textContent || '').trim();
        var artist = (artistEl.textContent || '').trim();
        var currentTime = (currentEl && currentEl.textContent) ? currentEl.textContent.trim() : '0:00';
        var totalTime = (totalEl && totalEl.textContent) ? totalEl.textContent.trim() : '0:00';
        var coverUrl = '';
        var coverImg = playerBar.querySelector('img.PlayerBarDesktopWithBackgroundProgressBar_cover__MKmEt');
        if (coverImg && coverImg.src) {
            coverUrl = coverImg.src;
            if (coverUrl.indexOf('/100x100') !== -1) coverUrl = coverUrl.replace('/100x100', '/400x400');
            else if (coverUrl.indexOf('/200x200') !== -1) coverUrl = coverUrl.replace('/200x200', '/400x400');
        }
        var liked = false;
        var likeBtn = playerBar.querySelector(""button[data-test-id='LIKE_BUTTON']"");
        if (!likeBtn && playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"")) likeBtn = playerBar.querySelector("".PlayerBarDesktopWithBackgroundProgressBar_sonata__mGFb_"").querySelector(""button:last-of-type"");
        if (likeBtn) {
            if (likeBtn.getAttribute('aria-pressed') === 'true') liked = true;
            else { var use = likeBtn.querySelector('svg use'); var href = use ? (use.getAttribute('xlink:href') || use.getAttribute('href') || '') : ''; if (href.indexOf('liked_xs') !== -1) liked = true; }
        }
        var shuffle = false;
        var shuffleBtn = playerBar.querySelector(""button[data-test-id='SHUFFLE_BUTTON']"") || playerBar.querySelector(""button[data-test-id='RANDOM_BUTTON']"");
        if (!shuffleBtn) {
            var buttons = playerBar.querySelectorAll('button');
            for (var i = 0; i < buttons.length; i++) {
                var b = buttons[i];
                var label = (b.getAttribute('aria-label') || b.getAttribute('title') || '').toLowerCase();
                var use = b.querySelector('svg use');
                var href = use ? (use.getAttribute('xlink:href') || use.getAttribute('href') || '').toLowerCase() : '';
                if (label.indexOf('случайн') !== -1 || label.indexOf('перемеш') !== -1 || label.indexOf('shuffle') !== -1 || href.indexOf('shuffle') !== -1 || href.indexOf('random') !== -1) { shuffleBtn = b; break; }
            }
        }
        if (shuffleBtn && shuffleBtn.getAttribute('aria-pressed') === 'true') shuffle = true;
        return { success: true, artist: artist, title: title, currentTime: currentTime, totalTime: totalTime, coverUrl: coverUrl, liked: liked, shuffle: shuffle };
    } catch (e) { return { success: false, message: e.message }; }
})()
";
        return SendCdpEvaluate(ws, jsCode, ct);
    }

    private static CdpEvalValue SendCdpEvaluate(ClientWebSocket ws, string expression, CancellationToken ct)
    {
        var request = new
        {
            id = 1,
            method = "Runtime.evaluate",
            @params = new { expression = expression, returnByValue = true }
        };
        var requestJson = JsonConvert.SerializeObject(request);
        var requestBytes = Encoding.UTF8.GetBytes(requestJson);
        ws.SendAsync(new ArraySegment<byte>(requestBytes), WebSocketMessageType.Text, true, ct).GetAwaiter().GetResult();

        var buffer = new byte[8192];
        var result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).GetAwaiter().GetResult();
        var responseJson = Encoding.UTF8.GetString(buffer, 0, result.Count);
        var response = JsonConvert.DeserializeObject<CdpResponse>(responseJson);
        return response?.result?.result?.value;
    }
}

public class Logger
{
    private readonly IInlineInvokeProxy _cph;
    private readonly string _prefix;

    public Logger(IInlineInvokeProxy cph, string prefix)
    {
        _cph = cph;
        _prefix = prefix;
    }

    public void Verbose(string message)
    {
        message = string.Format("{0} {1}", _prefix, message);
        _cph.LogVerbose(message);
    }

    public void Verbose(string message, params object[] additional)
    {
        var finalMessage = additional.Length > 0 ? $"{message}, {string.Join(", ", additional)}" : message;
        Verbose(finalMessage);
    }

    public void Debug(string message)
    {
        message = string.Format("{0} {1}", _prefix, message);
        _cph.LogDebug(message);
    }

    public void Debug(string message, params object[] additional)
    {
        var finalMessage = additional.Length > 0 ? $"{message}, {string.Join(", ", additional)}" : message;
        Debug(finalMessage);
    }

    public void Info(string message)
    {
        message = string.Format("{0} {1}", _prefix, message);
        _cph.LogInfo(message);
    }

    public void Info(string message, params object[] additional)
    {
        var finalMessage = additional.Length > 0 ? $"{message}, {string.Join(", ", additional)}" : message;
        Info(finalMessage);
    }

    public void Warn(string message)
    {
        message = string.Format("{0} {1}", _prefix, message);
        _cph.LogWarn(message);
    }

    public void Warn(string message, params object[] additional)
    {
        var finalMessage = additional.Length > 0 ? $"{message}, {string.Join(", ", additional)}" : message;
        Warn(finalMessage);
    }

    public void Error(string message)
    {
        message = string.Format("{0} {1}", _prefix, message);
        _cph.LogError(message);
    }

    public void Error(string message, params object[] additional)
    {
        var finalMessage = additional.Length > 0 ? $"{message}, {string.Join(", ", additional)}" : message;
        Error(finalMessage);
    }
}

internal class CdpTarget
{
    public string type { get; set; }
    public string webSocketDebuggerUrl { get; set; }
}

internal class CdpResponse
{
    public CdpResultWrapper result { get; set; }
}

internal class CdpResultWrapper
{
    public CdpEvalResult result { get; set; }
}

internal class CdpEvalResult
{
    public CdpEvalValue value { get; set; }
}

internal class CdpEvalValue
{
    public bool? success { get; set; }
    public bool? isPlaying { get; set; }
    public bool? isShuffleOn { get; set; }
    public bool? liked { get; set; }
    public string message { get; set; }
    public string artist { get; set; }
    public string title { get; set; }
    public string currentTime { get; set; }
    public string totalTime { get; set; }
    public string coverUrl { get; set; }
}
