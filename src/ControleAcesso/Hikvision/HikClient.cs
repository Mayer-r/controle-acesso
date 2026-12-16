using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace ControleAcesso.Hikvision;

public class HikException : Exception
{
    public int HttpStatus { get; }
    public string? SubStatusCode { get; }

    public HikException(string msg, int httpStatus = 0, string? sub = null) : base(msg)
    {
        HttpStatus = httpStatus;
        SubStatusCode = sub;
    }
}

public record InfoDispositivo(string? Nome, string? Modelo, string? NumeroSerie, string? Firmware);

/// <summary>
/// Cliente ISAPI para terminais de controle de acesso Hikvision (linha MinMoe / DS-K1T...).
/// Autenticação Digest feita pelo próprio HttpClientHandler do .NET.
/// </summary>
public sealed class HikClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;

    public HikClient(string ip, int porta, string usuario, string senha, TimeSpan? timeout = null)
    {
        _base = porta == 80 ? $"http://{ip}" : $"http://{ip}:{porta}";
        var cred = new CredentialCache
        {
            { new Uri(_base), "Digest", new NetworkCredential(usuario, senha) },
            { new Uri(_base), "Basic", new NetworkCredential(usuario, senha) }
        };
        var handler = new SocketsHttpHandler { Credentials = cred, PreAuthenticate = false };
        _http = new HttpClient(handler) { BaseAddress = new Uri(_base), Timeout = timeout ?? TimeSpan.FromSeconds(15) };
    }

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------ base

    private async Task<(int status, JsonNode? json, string raw)> Enviar(HttpMethod metodo, string path, HttpContent? conteudo, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(metodo, path) { Content = conteudo };
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HikException($"Sem resposta do equipamento {_base} (timeout).");
        }
        catch (HttpRequestException e)
        {
            throw new HikException($"Não foi possível conectar em {_base}: {e.Message}");
        }

        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            if (raw.TrimStart().StartsWith('{'))
            {
                try { json = JsonNode.Parse(raw); } catch (JsonException) { }
            }
            return ((int)resp.StatusCode, json, raw);
        }
    }

    private static void ExigirOk(int status, JsonNode? json, string raw, string acao)
    {
        if (status == 401) throw new HikException($"{acao}: usuário ou senha do equipamento incorretos.", 401);
        if (status == 200) return;
        var sub = json?["subStatusCode"]?.ToString();
        var msg = json?["errorMsg"]?.ToString() ?? json?["statusString"]?.ToString();
        if (sub == null && raw.Contains("<subStatusCode>"))
        {
            try { sub = XDocument.Parse(raw).Descendants().FirstOrDefault(e => e.Name.LocalName == "subStatusCode")?.Value; }
            catch { /* corpo não é XML */ }
        }
        throw new HikException($"{acao}: HTTP {status} {sub} {msg}".Trim(), status, sub);
    }

    private static StringContent Json(object corpo) =>
        new(JsonSerializer.Serialize(corpo), Encoding.UTF8, "application/json");

    public async Task<JsonNode?> GetJson(string path, CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Get, path, null, ct);
        ExigirOk(st, js, raw, $"GET {path}");
        return js;
    }

    public async Task<JsonNode?> PutJson(string path, object corpo, CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Put, path, Json(corpo), ct);
        ExigirOk(st, js, raw, $"PUT {path}");
        return js;
    }

    public async Task<JsonNode?> PostJson(string path, object corpo, CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Post, path, Json(corpo), ct);
        ExigirOk(st, js, raw, $"POST {path}");
        return js;
    }

    // ------------------------------------------------------------------ dispositivo

    public async Task<InfoDispositivo> InfoAsync(CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Get, "/ISAPI/System/deviceInfo", null, ct);
        ExigirOk(st, js, raw, "Ler informações do equipamento");
        try
        {
            var x = XDocument.Parse(raw);
            string? Campo(string n) => x.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value;
            return new InfoDispositivo(Campo("deviceName"), Campo("model"), Campo("serialNumber"), Campo("firmwareVersion"));
        }
        catch
        {
            return new InfoDispositivo(null, null, null, null);
        }
    }

    /// <summary>Hora atual do equipamento (com fuso, quando ele informa).</summary>
    public async Task<DateTimeOffset> LerRelogioAsync(CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Get, "/ISAPI/System/time", null, ct);
        ExigirOk(st, js, raw, "Ler relógio do equipamento");
        var local = XDocument.Parse(raw).Descendants().FirstOrDefault(e => e.Name.LocalName == "localTime")?.Value?.Trim();
        if (local != null && DateTimeOffset.TryParse(local, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var d))
            return d;
        throw new HikException("Não consegui ler a hora do equipamento.");
    }

    /// <summary>Acerta data, hora e fuso do equipamento pelo relógio deste servidor.</summary>
    public async Task AcertarRelogioAsync(CancellationToken ct = default)
    {
        var agora = DateTimeOffset.Now;
        // Fuso no formato POSIX do Hikvision: sinal invertido (UTC-3 => "CST+3:00:00")
        var off = agora.Offset;
        var fuso = $"CST{(off <= TimeSpan.Zero ? "+" : "-")}{Math.Abs(off.Hours)}:{Math.Abs(off.Minutes):00}:00";
        var xml = $"""
            <Time version="2.0" xmlns="http://www.isapi.org/ver20/XMLSchema">
              <timeMode>manual</timeMode>
              <localTime>{agora:yyyy-MM-ddTHH:mm:ss}</localTime>
              <timeZone>{fuso}</timeZone>
            </Time>
            """;
        var (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/System/time",
            new StringContent(xml, Encoding.UTF8, "application/xml"), ct);
        ExigirOk(st, js, raw, "Acertar relógio do equipamento");
    }

    public async Task AbrirPortaAsync(int porta = 1, CancellationToken ct = default)
    {
        const string xml = "<RemoteControlDoor version=\"2.0\" xmlns=\"http://www.isapi.org/ver20/XMLSchema\"><cmd>open</cmd></RemoteControlDoor>";
        var (st, js, raw) = await Enviar(HttpMethod.Put, $"/ISAPI/AccessControl/RemoteControl/door/{porta}",
            new StringContent(xml, Encoding.UTF8, "application/xml"), ct);
        ExigirOk(st, js, raw, "Abrir porta");
    }

    public record ResultadoEventos(int Slot, string Acao, bool? TesteOk, string? Outros);

    /// <summary>
    /// Configura o equipamento para enviar cada evento (HTTP push) para o nosso servidor.
    /// Não apaga destinos de outros sistemas: reaproveita o slot que já aponta para nós,
    /// senão usa um slot vazio. Se todos estiverem ocupados por outros, não mexe e avisa.
    /// </summary>
    public async Task<ResultadoEventos> ConfigurarEnvioEventosAsync(string ipServidor, int portaServidor, string caminho, CancellationToken ct = default)
    {
        var (st, js, raw) = await Enviar(HttpMethod.Get, "/ISAPI/Event/notification/httpHosts", null, ct);
        ExigirOk(st, js, raw, "Ler destinos de eventos do equipamento");

        var slots = new List<(int Id, string Ip, string Url, int Porta)>();
        try
        {
            foreach (var h in XDocument.Parse(raw).Descendants().Where(e => e.Name.LocalName == "HttpHostNotification"))
            {
                string Campo(string n) => h.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value?.Trim() ?? "";
                if (int.TryParse(Campo("id"), out var id))
                    slots.Add((id, Campo("ipAddress"), Campo("url"), int.TryParse(Campo("portNo"), out var p) ? p : 0));
            }
        }
        catch (System.Xml.XmlException) { /* resposta inesperada: trata como lista vazia */ }

        bool Vazio((int Id, string Ip, string Url, int Porta) s) =>
            string.IsNullOrEmpty(s.Ip) || s.Ip == "0.0.0.0" || s.Ip == "::";

        var nosso = slots.FirstOrDefault(s => s.Url == caminho && !Vazio(s));
        var livre = slots.FirstOrDefault(Vazio);
        int slot;
        string acao;
        if (nosso.Id > 0) { slot = nosso.Id; acao = nosso.Ip == ipServidor && nosso.Porta == portaServidor ? "já configurado" : "atualizado"; }
        else if (livre.Id > 0) { slot = livre.Id; acao = "configurado"; }
        else if (slots.Count == 0) { slot = 1; acao = "configurado"; }
        else
        {
            var ocupados = string.Join(", ", slots.Select(s => $"{s.Ip}:{s.Porta}{s.Url}"));
            throw new HikException($"Todos os destinos de evento do equipamento estão ocupados por outros sistemas ({ocupados}). " +
                                   "Libere um deles na interface web do facial (Rede > Avançado > Escuta HTTP / Centro de alarme) e tente de novo.", 409);
        }

        var xml = $"""
            <HttpHostNotification version="2.0" xmlns="http://www.isapi.org/ver20/XMLSchema">
              <id>{slot}</id>
              <url>{caminho}</url>
              <protocolType>HTTP</protocolType>
              <parameterFormatType>JSON</parameterFormatType>
              <addressingFormatType>ipaddress</addressingFormatType>
              <ipAddress>{ipServidor}</ipAddress>
              <portNo>{portaServidor}</portNo>
              <httpAuthenticationMethod>none</httpAuthenticationMethod>
            </HttpHostNotification>
            """;
        (st, js, raw) = await Enviar(HttpMethod.Put, $"/ISAPI/Event/notification/httpHosts/{slot}",
            new StringContent(xml, Encoding.UTF8, "application/xml"), ct);
        if (st == 404 || st == 405)
        {
            // firmwares que só aceitam a lista inteira: reenvia a lista mantendo os outros slots
            var lista = new StringBuilder("<HttpHostNotificationList version=\"2.0\" xmlns=\"http://www.isapi.org/ver20/XMLSchema\">");
            var (_, _, raw0) = await Enviar(HttpMethod.Get, "/ISAPI/Event/notification/httpHosts", null, ct);
            foreach (var h in XDocument.Parse(raw0).Descendants().Where(e => e.Name.LocalName == "HttpHostNotification"))
            {
                var id = h.Elements().FirstOrDefault(e => e.Name.LocalName == "id")?.Value;
                if (id == slot.ToString()) continue;
                lista.Append(h.ToString(SaveOptions.DisableFormatting));
            }
            lista.Append(xml.Replace(" version=\"2.0\" xmlns=\"http://www.isapi.org/ver20/XMLSchema\"", ""));
            lista.Append("</HttpHostNotificationList>");
            (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/Event/notification/httpHosts",
                new StringContent(lista.ToString(), Encoding.UTF8, "application/xml"), ct);
        }
        ExigirOk(st, js, raw, "Configurar envio de eventos");

        // Teste: o equipamento faz uma chamada de teste ao servidor (nem todo firmware suporta)
        bool? testeOk = null;
        try
        {
            var (stT, _, _) = await Enviar(HttpMethod.Post, $"/ISAPI/Event/notification/httpHosts/{slot}/test", null, ct);
            testeOk = stT == 200 ? true : stT is 404 or 405 or 403 ? null : false;
        }
        catch (HikException) { testeOk = false; }

        var outros = string.Join(", ", slots.Where(s => s.Id != slot && !Vazio(s)).Select(s => $"{s.Ip}:{s.Porta}{s.Url}"));
        return new ResultadoEventos(slot, acao, testeOk, outros.Length > 0 ? outros : null);
    }

    // ------------------------------------------------------------------ regras de horário

    public async Task GravarRegraAsync(int numero, string nome, Dictionary<string, List<string[]>> horarios, CancellationToken ct = default)
    {
        var cfg = new List<object>();
        foreach (var dia in Data.Regra.Dias)
        {
            var faixas = horarios.TryGetValue(dia, out var f) ? f : new List<string[]>();
            for (var i = 1; i <= 8; i++)
            {
                if (i <= faixas.Count)
                {
                    var ini = faixas[i - 1][0];
                    var fim = faixas[i - 1][1];
                    cfg.Add(new
                    {
                        week = dia, id = i, enable = true,
                        TimeSegment = new { beginTime = ini + ":00", endTime = fim == "23:59" ? "23:59:59" : fim + ":00" }
                    });
                }
                else
                {
                    cfg.Add(new
                    {
                        week = dia, id = i, enable = false,
                        TimeSegment = new { beginTime = "00:00:00", endTime = "00:00:00" }
                    });
                }
            }
        }

        await PutJson($"/ISAPI/AccessControl/UserRightWeekPlanCfg/{numero}?format=json",
            new { UserRightWeekPlanCfg = new { enable = true, WeekPlanCfg = cfg } }, ct);

        await PutJson($"/ISAPI/AccessControl/UserRightPlanTemplate/{numero}?format=json",
            new { UserRightPlanTemplate = new { enable = true, templateName = nome, weekPlanNo = numero, holidayGroupNo = "" } }, ct);
    }

    public Task DesativarRegraAsync(int numero, CancellationToken ct = default) =>
        PutJson($"/ISAPI/AccessControl/UserRightPlanTemplate/{numero}?format=json",
            new { UserRightPlanTemplate = new { enable = false, templateName = "", weekPlanNo = numero, holidayGroupNo = "" } }, ct);

    // ------------------------------------------------------------------ pessoas

    public async Task GravarPessoaAsync(string employeeNo, string nome, int template, DateTime? de, DateTime? ate, CancellationToken ct = default)
    {
        var inicio = (de ?? new DateTime(2000, 1, 1)).ToString("yyyy-MM-ddTHH:mm:ss");
        var fim = (ate ?? new DateTime(2037, 12, 31, 23, 59, 59)).ToString("yyyy-MM-ddTHH:mm:ss");
        var corpo = new
        {
            UserInfo = new
            {
                employeeNo,
                name = nome.Length > 32 ? nome[..32] : nome,
                userType = "normal",
                Valid = new { enable = true, beginTime = inicio, endTime = fim, timeType = "local" },
                doorRight = "1",
                RightPlan = new[] { new { doorNo = 1, planTemplateNo = template.ToString() } }
            }
        };

        // Tenta atualizar; se a pessoa ainda não existe no equipamento, cria.
        var (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/AccessControl/UserInfo/Modify?format=json", Json(corpo), ct);
        if (st == 200) return;
        var sub = js?["subStatusCode"]?.ToString();
        if (sub == "employeeNoNotExist")
        {
            await PostJson("/ISAPI/AccessControl/UserInfo/Record?format=json", corpo, ct);
            return;
        }
        ExigirOk(st, js, raw, "Gravar pessoa");
    }

    /// <summary>Remove a pessoa do equipamento (rosto e cartões vão junto). Não falha se ela já não existir.</summary>
    public async Task RemoverPessoaAsync(string employeeNo, CancellationToken ct = default)
    {
        var corpo = new { UserInfoDelCond = new { EmployeeNoList = new[] { new { employeeNo } } } };
        var (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/AccessControl/UserInfo/Delete?format=json", Json(corpo), ct);
        if (st == 200) return;
        var sub = js?["subStatusCode"]?.ToString();
        if (sub == "employeeNoNotExist") return;
        ExigirOk(st, js, raw, "Remover pessoa");
    }

    /// <summary>Envia (ou substitui) a foto do rosto da pessoa.</summary>
    public async Task EnviarRostoAsync(string employeeNo, byte[] jpeg, CancellationToken ct = default)
    {
        // O firmware Hikvision é exigente com o formato do multipart:
        // nomes dos campos entre aspas e boundary SEM aspas no Content-Type.
        // O MultipartFormDataContent padrão do .NET faz o contrário, e o equipamento
        // responde "MessageParametersLack".
        MultipartFormDataContent Montar()
        {
            var boundary = "----hik" + Guid.NewGuid().ToString("N");
            var mp = new MultipartFormDataContent(boundary);
            mp.Headers.Remove("Content-Type");
            mp.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);

            var meta = new StringContent(
                JsonSerializer.Serialize(new { faceLibType = "blackFD", FDID = "1", FPID = employeeNo }),
                Encoding.UTF8);
            meta.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            meta.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"FaceDataRecord\"" };
            mp.Add(meta);

            var img = new ByteArrayContent(jpeg);
            img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            img.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "\"img\"", FileName = "\"rosto.jpg\""
            };
            mp.Add(img);
            return mp;
        }

        // 1ª tentativa: FDSetUp = cria ou substitui (firmwares mais novos)
        var (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/Intelligent/FDLib/FDSetUp?format=json", Montar(), ct);
        if (st == 200) return;
        var erroSetUp = $"FDSetUp: HTTP {st} {js?["subStatusCode"]} {js?["errorMsg"]}".Trim();

        // 2ª tentativa: FaceDataRecord (firmwares antigos ou sem suporte ao FDSetUp)
        if (st != 401)
        {
            var (st2, js2, raw2) = await Enviar(HttpMethod.Post, "/ISAPI/Intelligent/FDLib/FaceDataRecord?format=json", Montar(), ct);
            if (st2 == 200) return;
            // rosto já cadastrado: apaga e grava de novo
            if ((js2?["subStatusCode"]?.ToString() ?? "").Contains("Exist", StringComparison.OrdinalIgnoreCase))
            {
                await Enviar(HttpMethod.Put, "/ISAPI/Intelligent/FDLib/FDSearch/Delete?format=json&FDID=1&faceLibType=blackFD",
                    Json(new { FPID = new[] { new { value = employeeNo } } }), ct);
                (st2, js2, raw2) = await Enviar(HttpMethod.Post, "/ISAPI/Intelligent/FDLib/FaceDataRecord?format=json", Montar(), ct);
                if (st2 == 200) return;
            }
            throw new HikException(
                $"Enviar foto do rosto: {erroSetUp} | FaceDataRecord: HTTP {st2} {js2?["subStatusCode"]} {js2?["errorMsg"]}".Trim(),
                st2, js2?["subStatusCode"]?.ToString());
        }
        ExigirOk(st, js, raw, "Enviar foto do rosto");
    }

    // ------------------------------------------------------------------ cartões

    /// <summary>Cartões que o equipamento tem para a pessoa.</summary>
    public async Task<List<string>> ListarCartoesAsync(string employeeNo, CancellationToken ct = default)
    {
        var corpo = new
        {
            CardInfoSearchCond = new
            {
                searchID = Guid.NewGuid().ToString("N")[..8],
                searchResultPosition = 0,
                maxResults = 30,
                EmployeeNoList = new[] { new { employeeNo } }
            }
        };
        var (st, js, raw) = await Enviar(HttpMethod.Post, "/ISAPI/AccessControl/CardInfo/Search?format=json", Json(corpo), ct);
        var sub = js?["subStatusCode"]?.ToString();
        if (st == 404 || (sub ?? "").Contains("notSupport", StringComparison.OrdinalIgnoreCase))
            throw new HikException("Este equipamento não aceita cartões (CardInfo não suportado).", st, "notSupport");
        ExigirOk(st, js, raw, "Listar cartões");
        var lista = new List<string>();
        var itens = js?["CardInfoSearch"]?["CardInfo"]?.AsArray();
        if (itens != null)
            foreach (var i in itens)
            {
                var n = i?["cardNo"]?.ToString();
                if (!string.IsNullOrEmpty(n)) lista.Add(n);
            }
        return lista;
    }

    public async Task GravarCartaoAsync(string employeeNo, string cardNo, CancellationToken ct = default)
    {
        var corpo = new { CardInfo = new { employeeNo, cardNo, cardType = "normalCard" } };
        var (st, js, raw) = await Enviar(HttpMethod.Post, "/ISAPI/AccessControl/CardInfo/Record?format=json", Json(corpo), ct);
        if (st == 200) return;
        var sub = js?["subStatusCode"]?.ToString() ?? "";
        if (sub.Contains("Exist", StringComparison.OrdinalIgnoreCase))
            throw new HikException($"O cartão/TAG {cardNo} já está cadastrado para outra pessoa neste equipamento " +
                                   "(pode ter sido cadastrado por outro sistema). Remova-o lá ou use outro número.", st, sub);
        ExigirOk(st, js, raw, $"Gravar cartão {cardNo}");
    }

    public async Task RemoverCartoesAsync(IReadOnlyCollection<string> cardNos, CancellationToken ct = default)
    {
        if (cardNos.Count == 0) return;
        var corpo = new { CardInfoDelCond = new { CardNoList = cardNos.Select(c => new { cardNo = c }).ToArray() } };
        var (st, js, raw) = await Enviar(HttpMethod.Put, "/ISAPI/AccessControl/CardInfo/Delete?format=json", Json(corpo), ct);
        if (st == 200) return;
        if ((js?["subStatusCode"]?.ToString() ?? "").Contains("NotExist", StringComparison.OrdinalIgnoreCase)) return;
        ExigirOk(st, js, raw, "Remover cartões");
    }

    // ------------------------------------------------------------------ eventos

    /// <summary>Busca o histórico de eventos de acesso (major 5) no período.</summary>
    public async Task<List<JsonNode>> BuscarEventosAsync(DateTime inicio, DateTime fim, CancellationToken ct = default)
    {
        var lista = new List<JsonNode>();
        var pos = 0;
        var searchId = Guid.NewGuid().ToString("N")[..8];
        while (true)
        {
            var js = await PostJson("/ISAPI/AccessControl/AcsEvent?format=json", new
            {
                AcsEventCond = new
                {
                    searchID = searchId,
                    searchResultPosition = pos,
                    maxResults = 30,
                    major = 5,
                    minor = 0,
                    startTime = inicio.ToString("yyyy-MM-ddTHH:mm:ss") + Fuso(inicio),
                    endTime = fim.ToString("yyyy-MM-ddTHH:mm:ss") + Fuso(fim)
                }
            }, ct);
            var ev = js?["AcsEvent"];
            var itens = ev?["InfoList"]?.AsArray();
            if (itens != null)
                foreach (var i in itens)
                    if (i != null) lista.Add(i.DeepClone());
            var qtd = ev?["numOfMatches"]?.GetValue<int>() ?? 0;
            pos += qtd;
            if (ev?["responseStatusStrg"]?.ToString() != "MORE" || qtd == 0 || lista.Count > 5000) break;
        }
        return lista;
    }

    private static string Fuso(DateTime d)
    {
        var off = TimeZoneInfo.Local.GetUtcOffset(d);
        return (off < TimeSpan.Zero ? "-" : "+") + off.ToString(@"hh\:mm");
    }
}
