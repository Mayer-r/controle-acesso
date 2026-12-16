using System.Globalization;
using System.Text.Json.Nodes;
using ControleAcesso.Data;

namespace ControleAcesso.Hikvision;

public static class TraducaoEventos
{
    /// <summary>Tipos de evento que podem ser escolhidos por dispositivo.</summary>
    public static readonly (string Chave, string Nome)[] Tipos =
    {
        ("liberado", "Acesso liberado"),
        ("negado", "Acesso negado"),
        ("porta_aberta", "Porta aberta / fechada"),
        ("porta_tempo", "Porta aberta por muito tempo"),
        ("porta_forcada", "Porta forçada (arrombamento)"),
        ("porta_travada", "Porta destravada / travada"),
        ("botao", "Botão de saída"),
        ("remoto", "Abertura remota"),
        ("outros", "Outros eventos"),
    };

    public static bool TipoValido(string chave) => Tipos.Any(t => t.Chave == chave);

    // Códigos ISAPI (major/minor). major 5 = controle de acesso, major 3 = operação.
    // O que não estiver aqui cai em "outros" e aparece como "Evento major/minor":
    // é só acrescentar a linha quando descobrir o código no seu equipamento.
    private static readonly Dictionary<(int, int), (string Texto, bool? Liberado, string Tipo)> Mapa = new()
    {
        [(5, 1)] = ("Cartão válido: acesso liberado", true, "liberado"),
        [(5, 6)] = ("Cartão sem permissão nesta porta", false, "negado"),
        [(5, 7)] = ("Cartão fora do horário permitido", false, "negado"),
        [(5, 8)] = ("Cartão vencido", false, "negado"),
        [(5, 9)] = ("Cartão não cadastrado", false, "negado"),
        [(5, 38)] = ("Digital reconhecida: acesso liberado", true, "liberado"),
        [(5, 75)] = ("Rosto reconhecido: acesso liberado", true, "liberado"),
        [(5, 39)] = ("Digital: acesso negado", false, "negado"),
        [(5, 76)] = ("Rosto: acesso negado", false, "negado"),
        [(5, 21)] = ("Porta destravada", null, "porta_travada"),
        [(5, 22)] = ("Porta travada", null, "porta_travada"),
        [(5, 23)] = ("Porta aberta", null, "porta_aberta"),
        [(5, 24)] = ("Porta fechada", null, "porta_aberta"),
        [(5, 25)] = ("Porta forçada (abertura anormal)", null, "porta_forcada"),
        [(5, 26)] = ("Porta aberta por muito tempo", null, "porta_tempo"),
        [(5, 33)] = ("Botão de saída acionado", null, "botao"),
        [(3, 1024)] = ("Porta aberta remotamente", null, "remoto"),
    };

    public static (string Texto, bool? Liberado, string Tipo) Traduzir(int major, int minor) =>
        Mapa.TryGetValue((major, minor), out var t) ? t : ($"Evento {major}/{minor}", null, "outros");

    /// <summary>Diferença acima disso conta como relógio errado.</summary>
    public const int ToleranciaRelogioSeg = 120;

    /// <summary>Se o relógio do facial está errado (diferença medida), corrige o horário do evento.</summary>
    public static void CorrigirHorario(Evento ev, Dispositivo d)
    {
        if (d.RelogioDiferencaSeg is int dif && Math.Abs(dif) > ToleranciaRelogioSeg)
            ev.DataHora = ev.DataHora.AddSeconds(-dif);
    }

    /// <summary>O dispositivo quer registrar esse tipo? Filtro vazio = registra tudo.</summary>
    public static bool Aceita(Dispositivo d, string tipo) =>
        string.IsNullOrWhiteSpace(d.EventosFiltro) || d.EventosFiltro.Split(',').Contains(tipo);

    private static int Int(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<int>(out var i) ? i :
        int.TryParse(n?.ToString(), out var j) ? j : 0;

    private static long? Long(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<long>(out var i) ? i :
        long.TryParse(n?.ToString(), out var j) ? j : null;

    private static string? Texto(JsonNode? n)
    {
        var s = n?.ToString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static DateTime Data(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.LocalDateTime
            : DateTime.Now;

    /// <summary>Evento recebido em tempo real (HTTP push do equipamento).</summary>
    public static Evento? DePush(JsonNode raiz)
    {
        var ace = raiz["AccessControllerEvent"];
        if (ace == null) return null;   // heartbeat ou outro tipo de evento
        var major = Int(ace["majorEventType"]);
        var minor = Int(ace["subEventType"]);
        var (texto, lib, tipo) = Traduzir(major, minor);
        var emp = ace["employeeNoString"]?.ToString();
        if (string.IsNullOrEmpty(emp)) emp = ace["employeeNo"]?.ToString();
        return new Evento
        {
            DataHora = Data(raiz["dateTime"]?.ToString()),
            EmployeeNo = string.IsNullOrEmpty(emp) ? null : emp,
            NomePessoa = ace["name"]?.ToString(),
            CartaoNo = Texto(ace["cardNo"]),
            Major = major,
            Minor = minor,
            Descricao = texto,
            Liberado = lib,
            Categoria = tipo,
            SerialNo = Long(ace["serialNo"]),
            Origem = "tempo-real"
        };
    }

    /// <summary>Evento vindo da busca de histórico (AcsEvent).</summary>
    public static Evento DeHistorico(JsonNode i)
    {
        var major = Int(i["major"]);
        var minor = Int(i["minor"]);
        var (texto, lib, tipo) = Traduzir(major, minor);
        var emp = i["employeeNoString"]?.ToString();
        return new Evento
        {
            DataHora = Data(i["time"]?.ToString()),
            EmployeeNo = string.IsNullOrEmpty(emp) ? null : emp,
            NomePessoa = i["name"]?.ToString(),
            CartaoNo = Texto(i["cardNo"]),
            Major = major,
            Minor = minor,
            Descricao = texto,
            Liberado = lib,
            Categoria = tipo,
            SerialNo = Long(i["serialNo"]),
            Origem = "importado"
        };
    }
}
