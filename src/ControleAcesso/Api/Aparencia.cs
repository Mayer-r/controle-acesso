using System.Text.Json;
using System.Text.RegularExpressions;
using ControleAcesso.Data;
using ControleAcesso.Sync;

namespace ControleAcesso.Api;

/// <summary>Personalização visual (nome, logo e cores), guardada em dados/aparencia.json.</summary>
public record AparenciaCfg(string Nome, string CorPrimaria, string CorCabecalho, string? LogoArquivo, long Versao)
{
    public static readonly AparenciaCfg Padrao = new("Controle de Acesso", "#1f6feb", "#111827", null, 0);
}

public record AparenciaReq(string? Nome, string? CorPrimaria, string? CorCabecalho);

public static partial class Aparencia
{
    private static readonly object Trava = new();
    private const long MaxLogo = 5 * 1024 * 1024;
    private static AparenciaCfg? _cache;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex Cor();

    private static string Arquivo(Pastas p) => Path.Combine(p.Base, "aparencia.json");

    public static AparenciaCfg Ler(Pastas p)
    {
        lock (Trava)
        {
            if (_cache != null) return _cache;
            try
            {
                _cache = File.Exists(Arquivo(p))
                    ? JsonSerializer.Deserialize<AparenciaCfg>(File.ReadAllText(Arquivo(p))) ?? AparenciaCfg.Padrao
                    : AparenciaCfg.Padrao;
            }
            catch (JsonException) { _cache = AparenciaCfg.Padrao; }
            return _cache;
        }
    }

    private static void Gravar(Pastas p, AparenciaCfg cfg)
    {
        lock (Trava)
        {
            cfg = cfg with { Versao = DateTime.UtcNow.Ticks };
            File.WriteAllText(Arquivo(p), JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
            _cache = cfg;
        }
    }

    private static IResult Erro(string msg) => Results.Json(new { erro = msg }, statusCode: 400);

    private static object Dto(AparenciaCfg c) => new
    {
        nome = c.Nome, corPrimaria = c.CorPrimaria, corCabecalho = c.CorCabecalho,
        temLogo = c.LogoArquivo != null, versao = c.Versao
    };

    /// <summary>Tipo da imagem pelos primeiros bytes (não confia na extensão).</summary>
    private static string? TipoImagem(byte[] b)
    {
        if (b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "png";
        if (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "jpg";
        if (b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "webp";
        return null;   // SVG não é aceito de propósito: pode carregar script
    }

    public static void Mapear(WebApplication app)
    {
        // Leitura é pública: a tela de login precisa do nome, da logo e das cores
        app.MapGet("/api/aparencia", (Pastas p) => Results.Ok(Dto(Ler(p)))).AllowAnonymous();

        app.MapGet("/api/aparencia/logo", (Pastas p) =>
        {
            var c = Ler(p);
            if (c.LogoArquivo == null) return Results.NotFound();
            var caminho = Path.Combine(p.Base, c.LogoArquivo);
            if (!File.Exists(caminho)) return Results.NotFound();
            var tipo = Path.GetExtension(caminho) switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            return Results.File(caminho, tipo);
        }).AllowAnonymous();

        var adm = app.MapGroup("/api/aparencia").RequireAuthorization(Politicas.Admin);

        adm.MapPut("/", async (AparenciaReq req, Pastas p, AppDb db, HttpContext ctx) =>
        {
            var nome = (req.Nome ?? "").Trim();
            if (nome.Length is 0 or > 40) return Erro("O nome precisa ter de 1 a 40 caracteres.");
            if (!Cor().IsMatch(req.CorPrimaria ?? "") || !Cor().IsMatch(req.CorCabecalho ?? ""))
                return Erro("Cor inválida (use o formato #RRGGBB).");
            var c = Ler(p) with { Nome = nome, CorPrimaria = req.CorPrimaria!.ToLowerInvariant(), CorCabecalho = req.CorCabecalho!.ToLowerInvariant() };
            Gravar(p, c);
            await Auditar.Registrar(db, ctx, "Aparência alterada", $"nome \"{c.Nome}\", cor principal {c.CorPrimaria}, cabeçalho {c.CorCabecalho}");
            return Results.Ok(Dto(Ler(p)));
        });

        adm.MapPost("/logo", async (HttpRequest http, Pastas p, AppDb db, HttpContext ctx) =>
        {
            if (!http.HasFormContentType) return Erro("Envie a imagem como multipart/form-data.");
            var arq = (await http.ReadFormAsync()).Files.GetFile("logo");
            if (arq == null || arq.Length == 0) return Erro("Nenhuma imagem enviada.");
            if (arq.Length > MaxLogo) return Erro("Imagem muito grande (máx. 5 MB).");
            using var ms = new MemoryStream();
            await arq.CopyToAsync(ms);
            var bytes = ms.ToArray();
            var tipo = TipoImagem(bytes);
            if (tipo == null) return Erro("Use uma imagem PNG, JPG ou WEBP.");

            var antigo = Ler(p).LogoArquivo;
            var nome = $"logo_{DateTime.Now:yyyyMMddHHmmss}.{tipo}";
            await File.WriteAllBytesAsync(Path.Combine(p.Base, nome), bytes);
            Gravar(p, Ler(p) with { LogoArquivo = nome });
            if (antigo != null && antigo != nome) File.Delete(Path.Combine(p.Base, antigo));
            await Auditar.Registrar(db, ctx, "Logo alterada", $"{arq.FileName} ({bytes.Length / 1024} KB)");
            return Results.Ok(Dto(Ler(p)));
        });

        adm.MapDelete("/logo", async (Pastas p, AppDb db, HttpContext ctx) =>
        {
            var antigo = Ler(p).LogoArquivo;
            Gravar(p, Ler(p) with { LogoArquivo = null });
            if (antigo != null) File.Delete(Path.Combine(p.Base, antigo));
            await Auditar.Registrar(db, ctx, "Logo removida");
            return Results.Ok(Dto(Ler(p)));
        });

        adm.MapPost("/padrao", async (Pastas p, AppDb db, HttpContext ctx) =>
        {
            var logo = Ler(p).LogoArquivo;
            Gravar(p, AparenciaCfg.Padrao with { LogoArquivo = logo });
            await Auditar.Registrar(db, ctx, "Aparência restaurada para o padrão", "(logo mantida)");
            return Results.Ok(Dto(Ler(p)));
        });
    }
}
