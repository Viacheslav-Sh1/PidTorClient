// PidTorClient - Lampac module: torrent search via JacRed and playback via TorrServer
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace PidTorClient;

public class PiTorClient : BaseOnlineController
{
    private static readonly Regex RxQuality2160 = new(@"2160p|(4k|uhd)( |\]|,|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxQuality1080 = new(@"1080p", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxQuality720 = new(@"720p", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxHdr10 = new(@"\bHDR10", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // «HDRip» — это тип рипа, а не HDR: после HDR не должно идти буквы
    private static readonly Regex RxHdr = new(@"\bHDR\d*\+?(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxDolby = new(@"Dolby\s*Vision|\bDoVi\b|\bDV\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxHevc = new(@"HEVC|H\.?265|x265", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxBit10 = new(@"10[- ]?bit", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxDigits = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex RxExplicitRes = new(@"(?<!\d)(2160|1080|720|576|480|360)p", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Качество раздачи: сначала значение из выдачи JacRed (info.quality), если его нет — по названию.
    /// null — качество неизвестно или ниже 720p (такие раздачи показываются только при forceAll).
    /// </summary>
    private static string DetectQuality(string name, object jacQuality)
    {
        int q = 0;
        var m = RxDigits.Match(jacQuality?.ToString() ?? string.Empty);
        if (m.Success) int.TryParse(m.Value, out q);

        // Явное разрешение в названии надёжнее поля парсера: «UHD WEB-DL [H.264/1080p]» парсер считает 2160
        int explicitQ = 0;
        foreach (Match em in RxExplicitRes.Matches(name ?? string.Empty))
        {
            if (int.TryParse(em.Groups[1].Value, out int v) && v > explicitQ)
                explicitQ = v;
        }
        if (explicitQ > 0)
            q = explicitQ;

        if (q >= 2160) return "2160p";
        if (q >= 1080) return "1080p";
        if (q >= 720) return "720p";
        if (q > 0) return null; // JacRed определил качество ниже 720p

        if (RxQuality2160.IsMatch(name)) return "2160p";
        if (RxQuality1080.IsMatch(name)) return "1080p";
        if (RxQuality720.IsMatch(name)) return "720p";
        return null;
    }

    // Пользовательские regex (filter / filter_ignore): компилируются один раз, с таймаутом.
    // Некорректный regex не роняет запрос: ошибка пишется в консоль один раз, фильтр игнорируется.
    private static readonly ConcurrentDictionary<string, Regex> UserRegexCache = new();

    private static Regex UserRegex(string pattern, string settingName)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        return UserRegexCache.GetOrAdd(pattern, p =>
        {
            try
            {
                return new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                Console.WriteLine($"PIDTOR: некорректный regex в настройке {settingName}: {ex.Message}");
                return null;
            }
        });
    }

    private static bool SafeIsMatch(Regex rx, string text)
    {
        try { return rx.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>URL-safe base64 без паддинга (+ → -, / → _, без =).</summary>
    private static string EncodeMagnet(string magnet)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(magnet))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [HttpGet, Staticache(manually: true)]
    [Route("lite/pidtorclient")]
    async public Task<ActionResult> Index(string title, string original_title, short year, 
        string original_language, byte serial, short s = -1, bool rjson = false, 
        string pidtor = null, bool checksearch = false)
    {
        try
        {
            var init = ModInit.conf;
            if (!init.enable)
                return StatusCode(403);

            if (NoAccessGroup(init, out string error_msg))
                return Json(new { accsdb = true, msg = error_msg });

            // checksearch=true — серверный проверочный запрос самого Lampac («работает ли источник»).
            // Поиск в JacRed/Jackett на нём не запускаем: он выполняется только когда пользователь реально
            // открывает источник. Так проверка мгновенная, источник не серый и не зависит от скорости индексатора.
            if (checksearch)
            {
                return WarningTpl(title, original_title, serial, s,
                    "Поиск раздач",
                    "Выполняется при открытии источника",
                    "pidtorclient://check");
            }

            const string PluginMarker = "1";
            // Допускаем "1,1" на случай дублирования параметра клиентом
            if (!(pidtor ?? string.Empty).Split(',').Contains(PluginMarker))
            {
                return WarningTpl(title, original_title, serial, s,
                    init.msg_no_plugin,
                    init.msg_no_plugin_desc,
                    "pidtorclient://install");
            }

            // Защита источника: длина запроса ограничена, пустой запрос не отправляем
            const int MaxQueryLength = 200;
            if (title?.Length > MaxQueryLength) title = title.Substring(0, MaxQueryLength);
            if (original_title?.Length > MaxQueryLength) original_title = original_title.Substring(0, MaxQueryLength);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(original_title))
                return StatusCode(400);

            // В кэше лежит «сырой» ответ JacRed; фильтры и сортировка применяются при каждом запросе,
            // поэтому смена настроек (min_sid, размеры и т.д.) действует сразу, без новых запросов к JacRed.
            // Префикс raw: отделяет записи от кэша прежних версий (там хранился уже отфильтрованный список).
            // User-Agent клиента Lampa: запрос к API уходит с ним, как при поиске из самой Lampa
            string userAgent = Request.Headers["User-Agent"].ToString();

            var cache = await InvokeCacheResult<Result[]>(
                $"pidtorclient:raw:{title}:{original_title}:{year}:{original_language}:{serial}",
                20, textJson: true, onget: async e =>
            {
                var results = await FetchAsync(init, title, original_title, year, original_language, serial, userAgent);
                return results == null ? e.Fail("jacred") : e.Success(results);
            });

            if (!cache.IsSuccess)
                return OnError(cache.ErrorMsg);

            var torrents = FilterAndSort(init, cache.Value, title, original_title, serial);

            return ContentTpl(BuildTpl(torrents, title, original_title, year, original_language, serial, s, rjson));
        }
        catch (OperationCanceledException)
        {
            // Клиент закрыл запрос — это не сбой модуля
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"PIDTOR FATAL: {ex}");
            return StatusCode(500, "pidtorclient: внутренняя ошибка, подробности в логе Lampac");
        }
    }

    private const int SearchTimeoutSeconds = 8;

    /// <summary>Запрос к JacRed/Jackett без фильтрации. null — сбой (не кэшируется).</summary>
    private static async Task<Result[]> FetchAsync(PidTorClientSettings init, string title, string original_title,
        short year, string original_language, byte serial, string userAgent)
    {
        // Запрос повторяет поиск самой Lampa: apikey, Query, title, title_original, year, is_serial, Category[]
        // (Query у Lampa — оригинальное название, а при его отсутствии русское)
        string query = !string.IsNullOrWhiteSpace(original_title) ? original_title : title;
        string category = (serial == 1 ? "5000" : "2000") + (original_language == "ja" ? ",5070" : "");

        string uri = $"{init.redapi}/api/v2.0/indexers/all/results?apikey={Uri.EscapeDataString(init.apikey ?? string.Empty)}" +
                     $"&Query={Uri.EscapeDataString(query ?? string.Empty)}" +
                     $"&title={Uri.EscapeDataString(title ?? string.Empty)}" +
                     $"&title_original={Uri.EscapeDataString(original_title ?? string.Empty)}" +
                     $"&year={(year > 0 ? year.ToString() : "0000")}" +
                     $"&is_serial={(original_language == "ja" ? 5 : (serial + 1))}" +
                     $"&Category[]={category}";

        // User-Agent клиента Lampa; если его нет, Lampac использует стандартный
        var headers = string.IsNullOrWhiteSpace(userAgent) ? null : new List<HeadersModel> { new HeadersModel("user-agent", userAgent) };

        int timeout = init.search_timeout > 0 ? init.search_timeout : SearchTimeoutSeconds;

        // Прокси по настройкам модуля (useproxy / globalnameproxy / proxy); при useproxy=false — прямое соединение
        var proxyManager = new ProxyManager("pidtorclient", init);

        var root = await Http.Get<RootObject>(uri, timeoutSeconds: timeout, headers: headers, textJson: true, proxy: proxyManager.Get());

        // Сбой JacRed (таймаут/ошибка) не кэшируем как «пустой результат»
        if (root == null)
        {
            // Причину Http.Get не отдаёт (таймаут, HTTP-ошибка или неожиданный формат JSON); подробности есть в логе
            // Lampac при включённом serilog. Адрес пишем без параметров, чтобы в консоль не попал apikey
            Console.WriteLine($"PIDTOR: источник {init.redapi} не вернул разбираемый ответ");
            proxyManager.Refresh(); // после нескольких ошибок подряд Lampac переключит прокси
            return null;
        }

        proxyManager.Success();
        return root.Results ?? Array.Empty<Result>();
    }

    private static readonly Regex RxSizeName = new(@"^\s*(\d+(?:[.,]\d+)?)\s*([A-Za-zА-Яа-я]+)", RegexOptions.Compiled);

    /// <summary>Лимит размера в байтах из настройки в ГБ (1 ГБ = 1024^3 байт); 0 — без ограничения.</summary>
    private static long LimitBytes(double gb)
        => gb > 0 ? (long)(gb * 1024d * 1024d * 1024d) : 0;

    /// <summary>Размер раздачи в байтах: Size из JacRed, иначе из info.sizeName («12.4 GB»). 0 — размер неизвестен.</summary>
    private static long ResolveSize(Result torrent)
    {
        if (torrent.Size > 0)
            return torrent.Size.Value;

        var m = RxSizeName.Match(torrent.info?.sizeName ?? string.Empty);
        if (!m.Success)
            return 0;

        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            return 0;

        double multiplier = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "tb" or "tib" or "тб" => 1024d * 1024d * 1024d * 1024d,
            "gb" or "gib" or "гб" => 1024d * 1024d * 1024d,
            "mb" or "mib" or "мб" => 1024d * 1024d,
            "kb" or "kib" or "кб" => 1024d,
            _ => 0
        };

        return multiplier > 0 ? (long)(value * multiplier) : 0;
    }

    private static readonly HashSet<string> VoiceTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Дубляж", "DVO", "MVO", "AVO", "LVO", "VO" };
    private static readonly HashSet<string> VoiceLangs = new(StringComparer.OrdinalIgnoreCase)
        { "RUS", "ENG", "UKR", "BLR", "JPN", "KOR", "CHN", "FRA", "GER", "DEU", "SPA", "ITA" };

    /// <summary>
    /// info.voices для списка: DUB → «Дубляж», мусор («TV») отбрасывается, дубли склеиваются
    /// (HDRezka + HDRezka Studio → HDRezka Studio). Порядок: тип, студии, языки; до трёх и «+N».
    /// Так «Дубляж» попадает в сортировку, а студии не вытесняются кодами языков.
    /// </summary>
    private static string FormatVoices(string[] voices, out bool hasTypeOrStudio)
    {
        var types = new List<string>();
        var studios = new List<string>();
        var langs = new List<string>();

        foreach (var raw in voices)
        {
            string v = (raw ?? string.Empty).Trim();
            if (v.Length == 0 || v.Equals("TV", StringComparison.OrdinalIgnoreCase))
                continue;
            if (v.Equals("DUB", StringComparison.OrdinalIgnoreCase))
                v = "Дубляж";

            var target = VoiceTypes.Contains(v) ? types : VoiceLangs.Contains(v) ? langs : studios;
            if (!target.Contains(v, StringComparer.OrdinalIgnoreCase))
                target.Add(v);
        }

        studios = studios.Where(a => !studios.Any(b => b.Length > a.Length &&
            b.StartsWith(a + " ", StringComparison.OrdinalIgnoreCase))).ToList();

        hasTypeOrStudio = types.Count > 0 || studios.Count > 0;

        var all = types.Concat(studios).Concat(langs).ToList();
        if (all.Count == 0)
            return string.Empty;

        string result = string.Join(", ", all.Take(3));
        if (all.Count > 3)
            result += $" +{all.Count - 3}";
        return result;
    }

    // Клиент Lampa (Online/plugin.js): если вторая строка короче 30 символов, он добавляет в неё слоган фильма.
    // Короткую строку добиваем неразрывными пробелами (в интерфейсе их не видно); длиннее 60 он обрезает сам.
    private const int InfoMinLength = 30;

    private static string PadInfo(string line)
        => line.Length < InfoMinLength ? line + new string('\u00A0', InfoMinLength - line.Length) : line;

    private const int InfoMaxLength = 60;

    // Пометки озвучки в названии раздачи — только отдельными словами: « ст» не должно срабатывать на «Стэнтон»,
    // « d» — на «DV 8.1» или «DoMiNo». «дубляж» ищем и внутри слова («Продубляж»)
    private static readonly Regex RxDubTag = new(@"(?<![\p{L}\d])(дб|d)(?![\p{L}\d])|дубляж", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxMultiTag = new(@"(?<![\p{L}\d])(ст|пм)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxQualityToken = new(@"(?<=\d)p", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Lampa (Online/plugin.js, parseJsonDate): если у фильма в подписи пункта есть «\d+p» (1080p, 720p),
    /// плагин подменяет подпись названием фильма, а сам текст уходит в плашку качества внизу карточки.
    /// Заменяем латинскую «p» после цифры на кириллическую «р»: выглядит так же, но регулярка плагина не срабатывает.
    /// </summary>
    private static string SafeLine(string text)
        => RxQualityToken.Replace(text ?? string.Empty, m => m.Value == "P" ? "\u0420" : "\u0440");

    /// <summary>
    /// Вторая строка пункта списка (voice_name): трекер | [дата раздачи (сериалы)] | [качество] | размер и видео.
    /// Сиды не выводятся: Lampa считает отметку «просмотрено» от voice_name, и меняющееся число сидов её сбрасывало бы.
    /// Трекер идёт первым, по нему видно язык раздачи (rutracker, noname-club — русский, toloka — украинский).
    /// Длина держится в пределах 30..60 символов: Lampa обрезает всё после 60-го символа, поэтому при нехватке места
    /// отбрасывается дата раздачи (у сериалов), затем метки видео: 10-bit, H.265, «Dolby Vision» → «DV».
    /// </summary>
    private static string InfoLine(Torrent torrent, bool serial)
    {
        string sep = serial ? " | " : " / ";
        string tracker = (torrent.torrent?.Tracker ?? string.Empty).Trim().ToLowerInvariant();
        string media = (torrent.mediainfo ?? string.Empty).Trim(' ', '/');
        string date = serial && torrent.torrent != null && torrent.torrent.PublishDate != default
            ? torrent.torrent.PublishDate.ToString("dd.MM.yyyy")
            : null;

        string Compose(bool withDate, bool withQuality)
        {
            var parts = new List<string>();
            if (tracker.Length > 0) parts.Add(tracker);
            if (withDate && date != null) parts.Add(date);
            if (withQuality && !string.IsNullOrEmpty(torrent.quality)) parts.Add(torrent.quality);
            if (media.Length > 0) parts.Add(media);
            return string.Join(sep, parts);
        }

        string line = Compose(true, true);
        if (line.Length > InfoMaxLength) line = Compose(false, true);

        // Всё ещё длиннее 60 — последовательно сокращаем необязательные метки видео
        foreach (var (oldText, newText) in new[] { (" / 10-bit", ""), (" / H.265", ""), ("Dolby Vision", "DV") })
        {
            if (line.Length <= InfoMaxLength) break;
            media = media.Replace(oldText, newText);
            line = Compose(false, true);
        }

        return PadInfo(line);
    }

    /// <summary>Фильтры и сортировка. Выполняются при каждом запросе поверх кэша сырого ответа.</summary>
    private static List<Torrent> FilterAndSort(PidTorClientSettings init, Result[] results, string title,
        string original_title, byte serial)
    {
        var torrents = new List<Torrent>(results.Length);

        // Если лимит включён, раздачи с неизвестным размером считаются неподходящими
        long maxBytes = serial == 1
            ? LimitBytes(init.max_serial_size_gb)
            : LimitBytes(init.max_size_gb);

        foreach (var torrent in results)
        {
            string magnet = torrent.MagnetUri;
            string name = torrent.Title;

            if (string.IsNullOrEmpty(magnet) || string.IsNullOrEmpty(name))
                continue;

            long size = ResolveSize(torrent);
            if (maxBytes > 0 && (size <= 0 || size > maxBytes))
                continue;

            string lowerName = name.ToLowerInvariant();
            string trackerLower = (torrent.Tracker ?? string.Empty).ToLowerInvariant();
            string detectedQuality = DetectQuality(name, torrent.info?.quality);

            if (init.forceAll || detectedQuality != null)
            {
                int sid = torrent.Seeders ?? 0;

                int minSid = init.min_sid;
                if (init.fresh_days > 0 && torrent.PublishDate != default &&
                    (DateTime.UtcNow - torrent.PublishDate).TotalDays <= init.fresh_days)
                    minSid = Math.Min(minSid, init.min_sid_fresh);

                if (sid < minSid) continue;

                string mediainfo = torrent.info?.sizeName ?? "";
                if (!string.IsNullOrEmpty(mediainfo))
                    mediainfo += " / ";

                string voicename = string.Empty;
                bool voiceKnown = false;
                bool hasVoice = false;

                var voices = torrent.info?.voices;
                if (voices != null && voices.Length > 0)
                {
                    voicename = FormatVoices(voices, out voiceKnown);
                    hasVoice = voiceKnown;
                }

                // JacRed не назвал ни тип озвучки, ни студию (пусто или одни языки — RUS, UKR, ENG):
                // ищем по названию раздачи и трекеру и ставим найденное перед языками
                bool tolokaWithLangs = trackerLower == "toloka" && voicename.Length > 0;
                if (!voiceKnown && !tolokaWithLangs)
                {
                    string detected = string.Empty;
                    if (RxDubTag.IsMatch(lowerName))
                        detected += "Дубляж, ";
                    if (RxMultiTag.IsMatch(lowerName))
                        detected += "Многоголосый, ";
                    if (trackerLower == "lostfilm")
                        detected += "LostFilm, ";
                    else if (trackerLower == "toloka")
                        detected += "Украинский, ";
                    else
                        detected += VoiceDetector.Find(name, title, original_title);
                    detected = Regex.Replace(detected, ", +$", "");

                    if (detected.Length > 0)
                    {
                        voicename = voicename.Length > 0 ? $"{detected}, {voicename}" : detected;
                        // «Украинский» по трекеру — это язык, а не озвучка
                        hasVoice = detected.Split(", ").Any(x => x != "Украинский");
                    }
                }

                if (init.emptyVoice == false && string.IsNullOrEmpty(voicename))
                    continue;

                bool hdr10 = RxHdr10.IsMatch(name);
                bool hdr = hdr10 || RxHdr.IsMatch(name) ||
                           string.Equals(torrent.info?.videotype, "hdr", StringComparison.OrdinalIgnoreCase);
                bool dolby = RxDolby.IsMatch(name);

                var videoParts = new List<string>();
                if (hdr10) videoParts.Add("HDR10");
                else if (hdr) videoParts.Add("HDR");
                else if (!dolby) videoParts.Add("SDR");
                if (RxHevc.IsMatch(name)) videoParts.Add("H.265");
                if (dolby) videoParts.Add("Dolby Vision");
                if (!hdr && RxBit10.IsMatch(name)) videoParts.Add("10-bit");

                mediainfo += string.Join(" / ", videoParts);

                string filterText = $"{name}:{voicename}";

                var filterRx = UserRegex(init.filter, "filter");
                if (filterRx != null && !SafeIsMatch(filterRx, filterText))
                    continue;

                var ignoreRx = UserRegex(init.filter_ignore, "filter_ignore");
                if (ignoreRx != null && SafeIsMatch(ignoreRx, filterText))
                    continue;

                torrents.Add(new Torrent(name, voicename, hasVoice, magnet, sid,
                    detectedQuality ?? "480p",
                    size, mediainfo, torrent));
            }
        }

        // Сначала дубляж, затем раздачи с названной озвучкой (тип или студия; одни языки RUS/UKR/ENG не считаются),
        // внутри групп — по настройке sort. Наличие трекеров в magnet на порядок не влияет: ссылки Jackett/IndexBridge
        // не magnet, и они бы всегда проигрывали.
        var movies = torrents
            .OrderByDescending(i => i.voice.Contains("Дубляж"))
            .ThenByDescending(i => i.hasVoice);

        movies = init.sort == "size" ? movies.ThenByDescending(i => i.size) :
                 init.sort == "sid" ? movies.ThenByDescending(i => i.sid) :
                 movies.ThenByDescending(i => i.torrent.PublishDate);

        return movies.ToList();
    }

    private ITplResult BuildTpl(List<Torrent> torrents, string title, string original_title, short year,
        string original_language, byte serial, short s, bool rjson)
    {
        string en_title = HttpUtility.UrlEncode(title);
        string en_original_title = HttpUtility.UrlEncode(original_title);

        if (serial == 1)
        {
            if (s == -1)
            {
                var seasons = new HashSet<short>();
                string quality = torrents.Any(i => i.quality == "2160p") ? "2160p" :
                    torrents.Any(i => i.quality == "1080p") ? "1080p" : "720p";
                
                var tpl = new SeasonTpl(quality: quality);
                foreach (var t in torrents)
                {
                    if (t.torrent?.info?.seasons == null || t.torrent.info.seasons.Length == 0)
                        continue;
                    foreach (var item in t.torrent.info.seasons)
                        seasons.Add(item);
                }
                foreach (int season in seasons.OrderBy(i => i))
                {
                    tpl.Append($"{season} сезон",
                        $"{host}/lite/pidtorclient?rjson={rjson}&title={en_title}&original_title={en_original_title}&year={year}&original_language={original_language}&serial=1&s={season}",
                        season);
                }
                return tpl;
            }
            else
            {
                var mtpl = new MovieTpl(title, original_title);
                foreach (var torrent in torrents)
                {
                    if (torrent?.torrent?.info?.seasons == null || torrent.torrent.info.seasons.Length == 0)
                        continue;
                    if (!torrent.torrent.info.seasons.Contains(s))
                        continue;

                    string encodedMagnet = EncodeMagnet(torrent.magnet);
                    var seasonList = torrent.torrent.info.seasons.OrderBy(i => i);
                    string seasonStr = "Сезон " + string.Join(",", seasonList);
                    string title_line = $"{seasonStr}";
                    // Нет озвучки — вместо неё название раздачи
                    title_line += $" | {SafeLine(string.IsNullOrWhiteSpace(torrent.voice) ? torrent.name : torrent.voice)}";

                    mtpl.Append(title_line, $"pidtor://{encodedMagnet}?s={s}",
                        voice_name: InfoLine(torrent, serial: true), quality: "0");
                }
                return mtpl;
            }
        }
        else
        {
            var mtpl = new MovieTpl(title, original_title);
            foreach (var torrent in torrents)
            {
                string encodedMagnet = EncodeMagnet(torrent.magnet);
                // Озвучка не определилась — вместо неё название раздачи (заодно подпись не пустая:
                // MovieTpl молча пропускает пункты с пустой подписью)
                string voiceLine = SafeLine(string.IsNullOrWhiteSpace(torrent.voice) ? torrent.name : torrent.voice);
                mtpl.Append(voiceLine, $"pidtor://{encodedMagnet}",
                    voice_name: InfoLine(torrent, serial: false),
                    quality: torrent.quality.Replace("p", ""));
            }
            return mtpl;
        }
    }

    [HttpGet]
    [Staticache(cacheMinutes: 10, always: true, setHeadersNoCache: true)]
    [Route("pidtor-client.js")]
    public ActionResult Plugin()
    {
        var init = ModInit.conf;

        // Сообщения из init.conf; JsonSerializer сам экранирует строки для JS
        string msg = JsonSerializer.Serialize(new
        {
            noPlugin = init?.msg_no_plugin,
            noPluginDesc = init?.msg_no_plugin_desc,
            noTorrserver = init?.msg_no_torrserver,
            noTorrserverDesc = init?.msg_no_torrserver_desc
        });

        string js = PluginScript.Source.Replace("__PIDTOR_MSG__", msg);

        return Content(js, "application/javascript; charset=utf-8");
    }

    private ActionResult WarningTpl(string title, string original_title, byte serial, short s, 
        string warning_title, string warning_text, string action_url)
    {
        var mtpl = new MovieTpl(title, original_title);
        mtpl.Append(warning_title, action_url, voice_name: warning_text, quality: "0");
        return ContentTpl(mtpl);
    }
}