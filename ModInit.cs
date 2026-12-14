// PidTorClient - Lampac module: torrent search via JacRed and playback via TorrServer
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Microsoft.AspNetCore.Http;
using Shared;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;
using System.Collections.Generic;

namespace PidTorClient;

public class ModInit : IModuleLoaded, IModuleOnline
{
    public static string modpath;
    public static PidTorClientSettings conf;

    public List<ModuleOnlineItem> Invoke(HttpContext httpContext, RequestModel requestInfo, 
        string host, OnlineEventsModel args)
    {
        if (!conf.enable)
            return null;

        var md = new BaseSettings()
        {
            plugin = "PidTorClient",
            enable = conf.enable,
            enabled = conf.enable,
            displayname = conf.displayname,
            displayindex = conf.displayindex,
            group = conf.group,
            group_hide = conf.group_hide
        };

        return new List<ModuleOnlineItem>()
        {
            new(md, "pidtorclient", conf.displayname ?? "PidTor Client")
        };
    }

    public void Loaded(InitspaceModel baseconf)
    {
        modpath = baseconf.path;
        if (!CoreInit.conf.online.with_search.Contains("pidtorclient"))
            CoreInit.conf.online.with_search.Add("pidtorclient");

        updateConf();
        EventListener.UpdateInitFile += updateConf;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
        CoreInit.conf.online.with_search.Remove("pidtorclient");
    }

void updateConf()
{
    conf = ModuleInvoke.Init("PidTorClient", new PidTorClientSettings()
    {
        enable = true,
        displayindex = 552,
        min_sid = 10,
        fresh_days = 7,
        min_sid_fresh = 5,
        emptyVoice = true,
        redapi = "https://jac.red",
        apikey = "",
        msg_no_plugin = "⚠️ Плагин не установлен",
        msg_no_plugin_desc = "Установите плагин PidTorClient и настройте TorrServer",
        msg_no_torrserver = "⚠️ TorrServer недоступен",
        msg_no_torrserver_desc = "Проверьте настройки TorrServer в приложении"
    });
}
}