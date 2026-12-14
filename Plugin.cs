// PidTorClient - Lampac module: torrent search via JacRed and playback via TorrServer
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

namespace PidTorClient;

/// <summary>
/// Клиентский плагин Lampa (отдаётся по /pidtor-client.js).
/// Плейсхолдер __PIDTOR_MSG__ заменяется сервером на JSON с сообщениями из init.conf.
/// Сырой строковый литерал (""") не требует экранирования кавычек внутри JS.
/// </summary>
internal static class PluginScript
{
    public const string Source = """
(function () {
    'use strict';

    // Защита от повторной загрузки плагина
    if (window.__pidtor_client_loaded) return;
    window.__pidtor_client_loaded = true;

    // Сообщения подставляются сервером из init.conf
    var MSG = __PIDTOR_MSG__;

    var MAX_TICKS = 200;        // ~10 секунд ожидания готовности Lampa (200 x 50 мс)
    var MAX_FILE_RETRIES = 15;  // попытки получить список файлов торрента
    var FETCH_TIMEOUT_MS = 15000; // таймаут одного запроса к TorrServer

    var ticks = 0;
    var listenerAdded = false;
    var isPidTorPlaying = false;
    var runId = 0;              // номер запуска: отмена пользователем увеличивает его, и цепочка запросов обрывается

    function tsProblem() {
        Lampa.Noty.show((MSG.noTorrserver || 'TorrServer недоступен') + '. ' + (MSG.noTorrserverDesc || ''));
    }

    function release() {
        isPidTorPlaying = false;
    }

    // Добавляет pidtor=1 к запросам модуля (ровно один раз)
    function addUrlListener() {
        if (listenerAdded || typeof Lampa === 'undefined' || !Lampa.Listener) return;
        listenerAdded = true;

        Lampa.Listener.follow('request_before', function (e) {
            if (!e.params || typeof e.params.url !== 'string') return;
            if (e.params.url.indexOf('/lite/pidtorclient') === -1) return;
            if (e.params.url.indexOf('pidtor=') !== -1) return;
            e.params.url = Lampa.Utils.addUrlComponent(e.params.url, 'pidtor=1');
        });
    }

    function getTorrServerUrl() {
        var useLink = Lampa.Storage.get('torrserver_use_link', 'one');
        var url = Lampa.Storage.get(useLink === 'two' ? 'torrserver_url_two' : 'torrserver_url', '');
        if (!url) return null;
        if (url.indexOf('http') !== 0) url = window.location.protocol + '//' + url;
        return url.replace(/\/+$/, '');
    }

    function getHeaders() {
        var headers = {};
        try {
            var auth = Lampa.Storage.get('torrserver_auth', 'false');
            var login = Lampa.Storage.get('torrserver_login', '');
            var password = Lampa.Storage.get('torrserver_password', '');
            if ((auth === 'true' || auth === true) && login && password) {
                var raw = login + ':' + password;
                var encoded;
                try {
                    encoded = btoa(raw);
                } catch (e) {
                    // символы вне Latin-1: кодируем как UTF-8
                    encoded = btoa(unescape(encodeURIComponent(raw)));
                }
                headers['Authorization'] = 'Basic ' + encoded;
            }
        } catch (e) { /* без авторизации */ }
        return headers;
    }

    // Запрос к TorrServer: таймаут, проверка кода ответа, разбор JSON
    function tsFetch(url, options) {
        var ctrl = typeof AbortController !== 'undefined' ? new AbortController() : null;
        var timer = null;
        if (ctrl) {
            options.signal = ctrl.signal;
            timer = setTimeout(function () { ctrl.abort(); }, FETCH_TIMEOUT_MS);
        }
        return fetch(url, options).then(function (r) {
            if (timer) clearTimeout(timer);
            if (!r.ok) throw new Error('HTTP ' + r.status);
            return r.json();
        }, function (err) {
            if (timer) clearTimeout(timer);
            throw err;
        });
    }

    // URL-safe base64 (-, _, без =) -> строка UTF-8; старый формат (+, /, =) тоже читается
    function decodeMagnet(b64) {
        b64 = b64.replace(/-/g, '+').replace(/_/g, '/');
        while (b64.length % 4) b64 += '=';
        var binary = atob(b64);
        try {
            return decodeURIComponent(escape(binary));
        } catch (e) {
            return binary;
        }
    }

    // pidtor://<base64url magnet>[?s=<сезон>]
    function parsePidTorUrl(url) {
        var parts = url.substring('pidtor://'.length).split('?s=');
        var season = parts.length > 1 ? parseInt(parts[1], 10) : NaN;
        return {
            magnet: decodeMagnet(parts[0]),
            season: isNaN(season) ? null : season   // сезон 0 (спецвыпуски) тоже валиден
        };
    }

    function pickVideoFile(fileStats) {
        var exts = ['mkv', 'mp4', 'avi', 'm2ts', 'mov', 'wmv', 'flv', 'webm'];
        var videos = fileStats.filter(function (x) {
            return exts.indexOf(x.path.split('.').pop().toLowerCase()) >= 0;
        });
        if (videos.length === 0) videos = [fileStats[0]];
        return videos.sort(function (a, b) { return b.length - a.length; })[0];
    }

    function handlePlay(data, originalPlay) {
        if (isPidTorPlaying) return;

        var tsUrl = getTorrServerUrl();
        if (!tsUrl) {
            tsProblem();
            return;
        }

        var parsed;
        try {
            parsed = parsePidTorUrl(data.url);
        } catch (err) {
            Lampa.Noty.show('Ошибка: ' + err.message);
            return;
        }

        var headers = getHeaders();
        var savedTimeline = data.timeline;
        // Плагин Lampac не передаёт card в Player.play, поэтому берём карточку из активного экрана источника (Activity.movie)
        var savedCard = data.card || (function () {
            try {
                var act = Lampa.Activity.active();
                return (act && (act.movie || act.card)) || null;
            } catch (e) { return null; }
        })();
        var savedTitle = data.title;
        // Название для TorrServer и плеера берём из карточки: data.title — это строка списка (озвучка)
        var cardTitle = (savedCard && (savedCard.title || savedCard.name)) || savedTitle || '';

        isPidTorPlaying = true;

        var myRun = ++runId;
        // Запуск отменён пользователем (или начат другой): дальше цепочку запросов не продолжаем
        function cancelled() {
            return myRun !== runId;
        }

        Lampa.Loading.start(function () {
            runId++;
            release();
            Lampa.Loading.stop();
        }, 'Загрузка торрента...');

        Lampa.Loading.setText('Добавление торрента...');

        function fail(err) {
            if (cancelled()) return;
            Lampa.Loading.stop();
            if (err && err.message === 'HTTP 401') {
                Lampa.Noty.show('TorrServer: ошибка авторизации, проверьте логин и пароль');
            } else {
                tsProblem();
            }
            release();
        }

        tsFetch(tsUrl + '/torrents', {
            method: 'POST',
            headers: headers,
            body: JSON.stringify({
                action: 'add',
                link: parsed.magnet,
                title: '[LAMPA] ' + cardTitle,
                poster: '',
                save_to_db: false
            })
        })
        .then(function (json) {
            if (cancelled()) return;

            if (!json || !json.hash) {
                Lampa.Loading.stop();
                Lampa.Noty.show('Ошибка добавления торрента');
                release();
                return;
            }

            // Сериал: открываем стандартный выбор файлов Lampa
            if (parsed.season !== null) {
                Lampa.Loading.stop();
                Lampa.Torrent.open(json.hash, savedCard || { title: savedTitle, name: savedTitle });
                setTimeout(release, 1000);
                return;
            }

            // Фильм: ждём индексации и запускаем самый большой видеофайл
            Lampa.Loading.setText('Индексация торрента...');

            var retry = 0;

            function failOrRetry(message) {
                if (cancelled()) return;
                if (retry < MAX_FILE_RETRIES) {
                    retry++;
                    Lampa.Loading.setText('Индексация... (' + retry + '/' + MAX_FILE_RETRIES + ')');
                    setTimeout(tryGetFiles, 1000);
                } else {
                    Lampa.Loading.stop();
                    Lampa.Noty.show(message);
                    release();
                }
            }

            function tryGetFiles() {
                if (cancelled()) return;

                tsFetch(tsUrl + '/torrents', {
                    method: 'POST',
                    headers: headers,
                    body: JSON.stringify({ action: 'get', hash: json.hash })
                })
                .then(function (f) {
                    if (cancelled()) return;

                    if (f && f.file_stats && f.file_stats.length > 0) {
                        var videoFile = pickVideoFile(f.file_stats);

                        Lampa.Loading.stop();

                        originalPlay.call(Lampa.Player, {
                            url: Lampa.Torserver.stream(videoFile.path, json.hash, videoFile.id),
                            title: cardTitle || videoFile.path,
                            timeline: savedTimeline,
                            card: savedCard,
                            torrent_hash: json.hash
                        });

                        setTimeout(release, 1000);
                    } else {
                        failOrRetry('Не удалось получить файлы торрента');
                    }
                })
                .catch(function () {
                    failOrRetry('TorrServer не отвечает');
                });
            }

            setTimeout(tryGetFiles, 500);
        })
        .catch(fail);
    }

    function patchPlayer() {
        if (Lampa.Player.play.__pidtor) return;

        var originalPlay = Lampa.Player.play;

        var wrapper = function (data) {
            var url = data && data.url;
            if (typeof url === 'string' && url.indexOf('pidtor://') === 0) {
                handlePlay(data, originalPlay);
                return;
            }
            return originalPlay.apply(this, arguments);
        };
        wrapper.__pidtor = true;

        Lampa.Player.play = wrapper;
    }

    // Ждём готовности Lampa ограниченное время, подписка на запросы — один раз
    function tick() {
        if (typeof Lampa !== 'undefined') {
            addUrlListener();
            if (Lampa.Player && Lampa.Player.play && Lampa.Torserver) {
                patchPlayer();
                return;
            }
        }
        if (++ticks < MAX_TICKS) setTimeout(tick, 50);
    }

    tick();
})();

""";
}
