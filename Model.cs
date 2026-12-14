// PidTorClient - Lampac module: torrent search via JacRed and playback via TorrServer
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PidTorClient;

public class PidTorClientSettings : Shared.Models.Base.Igroup, Shared.Models.Base.Iproxy
{
    public bool enable { get; set; } = true;
    public string displayname { get; set; } = "PidTor Client";
    public int displayindex { get; set; } = 552;
    public int group { get; set; }
    public bool group_hide { get; set; }

    public string redapi { get; set; } = "https://jac.red";
    public string apikey { get; set; }

    public int min_sid { get; set; } = 10;
    // Свежие раздачи (моложе fresh_days дней) проходят по более мягкому порогу min_sid_fresh; fresh_days = 0 отключает
    public int fresh_days { get; set; } = 7;
    public int min_sid_fresh { get; set; } = 5;
    // Максимальный размер раздачи в гигабайтах (1 ГБ = 1024^3 байт); 0 - без ограничения
    public double max_size_gb { get; set; }
    public double max_serial_size_gb { get; set; }
    public bool forceAll { get; set; }
    public bool emptyVoice { get; set; } = true;
    public string sort { get; set; } = "sid";
    public string filter { get; set; }
    public string filter_ignore { get; set; }

    // Прокси для запросов к JacRed/Jackett (стандартные настройки Lampac)
    public bool useproxy { get; set; }
    public bool useproxystream { get; set; }
    public string globalnameproxy { get; set; }
    public Shared.Models.Base.ProxySettings proxy { get; set; }

    // Таймаут поиска в секундах (0 - по умолчанию 8; для источников с несколькими индексаторами лучше 15-20)
    public int search_timeout { get; set; }

	
	public string msg_no_plugin { get; set; } = "⚠️ Плагин не установлен";
	public string msg_no_plugin_desc { get; set; } = "Установите плагин PidTorClient и настройте TorrServer";
	public string msg_no_torrserver { get; set; } = "⚠️ TorrServer недоступен";
	public string msg_no_torrserver_desc { get; set; } = "Проверьте настройки TorrServer в приложении";
}

public class Torrent
{
    public Torrent() { }

    public Torrent(string name, string voice, bool hasVoice, string magnet, int sid, string quality, long size, string mediainfo, Result torrent)
    {
        this.name = name;
        this.voice = voice;
        this.hasVoice = hasVoice;
        this.magnet = magnet;
        this.sid = sid;
        this.quality = quality;
        this.size = size;
        this.mediainfo = mediainfo;
        this.torrent = torrent;
    }

    public string name { get; set; }
    public string voice { get; set; }
    // Озвучка названа явно (тип или студия, а не только язык RUS/UKR/ENG): влияет на порядок в списке
    public bool hasVoice { get; set; }
    public string magnet { get; set; }
    public int sid { get; set; }
    public string quality { get; set; }
    public long size { get; set; }
    public string mediainfo { get; set; }
    public Result torrent { get; set; }
}

public class Info
{
    public string[] voices { get; set; }
    public string sizeName { get; set; }
    public short[] seasons { get; set; }

    // Качество и тип видео из выдачи JacRed. quality — object, чтобы не падать на неожиданном формате (число/строка)
    public object quality { get; set; }
    public string videotype { get; set; }
}

public class Result
{
    public string Tracker { get; set; }
    public string Title { get; set; }
    public long? Size { get; set; }
    public int? Seeders { get; set; }
    public string MagnetUri { get; set; }
    public Info info { get; set; }
    [JsonConverter(typeof(TolerantDateTimeConverter))]
    public DateTime PublishDate { get; set; }
}

public class RootObject
{
    public Result[] Results { get; set; }
}

/// <summary>
/// Дата раздачи без падения на «неудобных» значениях: пустая строка, null, мусор → default (дата неизвестна).
/// Иначе один такой элемент делает весь ответ неразбираемым (Lampac разбирает ответ строго и молча возвращает null).
/// </summary>
public class TolerantDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            DateTime.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
            return value;

        reader.Skip(); // число, объект, null или непонятная строка: значение пропускаем
        return default;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}
