using System.Net;
using System.Text;
using System.Text.Json;

namespace ICeClass.VideoBooth.Transport;

public static class PhonePreparationPages
{
    public static string Public(PhonePreparationEnvelope? envelope) =>
        Encoding.UTF8.GetString(SiteAssets.Read("preparation-phone.html")!)
            .Replace("__RELAY_JSON__", JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    public static string Relay(PhonePreparationEnvelope envelope, string destination) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <title>正在准备展台连接</title><link rel="stylesheet" href="../assets/styles.css"><link rel="stylesheet" href="../assets/control-focus.css"><script type="module" src="../assets/phone-preparation-relay.js"></script></head>
        <body class="phone"><main class="relay-shell">
        <header class="masthead"><div class="brand"><img src="../assets/banban-portrait.webp" width="44" height="44" alt=""><h1>视频展台</h1></div></header>
        <section class="sheet setup-shell" aria-label="正在准备展台连接"><p class="setup-intro" role="status">已连到电脑，正在准备摄像头…</p>
        <form method="post" action="{{WebUtility.HtmlEncode(destination)}}">
        <input type="hidden" name="sessionId" value="{{WebUtility.HtmlEncode(envelope.SessionId)}}">
        <input type="hidden" name="payload" value="{{WebUtility.HtmlEncode(envelope.Payload)}}">
        <button class="primary wide" type="submit">继续连接</button></form></section></main></body></html>
        """;
}
