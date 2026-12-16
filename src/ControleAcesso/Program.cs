using ControleAcesso.Api;
using ControleAcesso.Data;
using ControleAcesso.Sync;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

// Como serviço do Windows a pasta atual é C:\Windows\System32, então usamos a pasta do executável.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : default
});
builder.Services.AddWindowsService(o => o.ServiceName = "ControleAcesso");

// Dados ficam na pasta "dados" (banco, fotos, chaves de criptografia).
// Pode ser trocada em "Dados:Pasta" no appsettings.json (ex.: D:\\ControleAcessoDados).
var pastaDados = builder.Configuration["Dados:Pasta"];
var pastas = new Pastas(string.IsNullOrWhiteSpace(pastaDados)
    ? Path.Combine(builder.Environment.ContentRootPath, "dados")
    : pastaDados);
builder.Services.AddSingleton(pastas);

builder.Services.AddDbContext<AppDb>(o =>
    o.UseSqlite($"Data Source={Path.Combine(pastas.Base, "controle.db")}",
        x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(pastas.Base, "chaves")))
    .SetApplicationName("ControleAcesso");

builder.Services.AddScoped<Equipamentos>();
builder.Services.AddHostedService<SyncWorker>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "controle_acesso";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        // API: responde 401 em vez de redirecionar para página de login
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        // A cada requisição confere se o operador ainda está ativo e se nada mudou
        // (senha, perfil): se mudou, a sessão cai na hora.
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var db = ctx.HttpContext.RequestServices.GetRequiredService<AppDb>();
            var op = await db.Operadores.FindAsync(Auditar.IdOperador(ctx.Principal!));
            if (op == null || !op.Ativo || op.Carimbo != ctx.Principal!.FindFirst("carimbo")?.Value)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            ctx.HttpContext.Items["trocarSenha"] = op.TrocarSenha;
        };
    });
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy(Politicas.Portaria, p => p.RequireRole(Perfis.Admin, Perfis.Operador, Perfis.Portaria));
    o.AddPolicy(Politicas.Operador, p => p.RequireRole(Perfis.Admin, Perfis.Operador));
    o.AddPolicy(Politicas.Admin, p => p.RequireRole(Perfis.Admin));
});

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
    db.Database.EnsureCreated();
    db.AtualizarEsquema();

    // Eventos gravados antes da classificação por tipo ficaram como "outros": reclassifica
    var antigos = await db.Eventos.Where(e => e.Categoria == "outros").ToListAsync();
    var mudou = 0;
    foreach (var e in antigos)
    {
        var (texto, lib, tipo) = ControleAcesso.Hikvision.TraducaoEventos.Traduzir(e.Major, e.Minor);
        if (tipo == "outros") continue;
        e.Categoria = tipo;
        e.Descricao = texto;
        e.Liberado = lib;
        mudou++;
    }
    if (mudou > 0)
    {
        await db.SaveChangesAsync();
        app.Logger.LogInformation("{N} evento(s) antigo(s) reclassificado(s) por tipo.", mudou);
    }

    // Primeiro acesso (ou recuperação): se não existe nenhum administrador ativo, cria/reativa
    // o administrador do appsettings.json. Depois disso, os operadores são gerenciados pelo painel.
    if (!await db.Operadores.AnyAsync(o => o.Perfil == Perfis.Admin && o.Ativo))
    {
        var login = (app.Configuration["Admin:Usuario"] ?? "admin").Trim().ToLowerInvariant();
        var senha = app.Configuration["Admin:Senha"];
        if (senha is null or "" or "TROQUE-ESTA-SENHA")
            app.Logger.LogWarning("Nenhum administrador ativo. Defina Admin:Senha no appsettings.json e reinicie.");
        else
        {
            var op = await db.Operadores.FirstOrDefaultAsync(o => o.Login == login);
            var recuperacao = op != null || await db.Operadores.AnyAsync();
            if (op == null) db.Operadores.Add(op = new Operador { Login = login, Nome = "Administrador" });
            op.Perfil = Perfis.Admin;
            op.Ativo = true;
            op.SenhaHash = Senhas.Hash(senha);
            op.TrocarSenha = recuperacao;   // na recuperação, obriga a trocar a senha
            op.Carimbo = Guid.NewGuid().ToString("N");
            db.Auditoria.Add(new Auditoria { Operador = "sistema", Acao = recuperacao ? "Administrador recuperado" : "Administrador criado", Detalhe = login });
            await db.SaveChangesAsync();
            app.Logger.LogWarning("Administrador '{Login}' {Acao} a partir do appsettings.json.", login, recuperacao ? "recuperado" : "criado");
        }
    }
}

app.UseDefaultFiles();
// "no-cache": o navegador sempre confere se o arquivo mudou (via ETag), assim
// uma versão nova do painel aparece sem precisar de Ctrl+F5.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache"
});
app.UseAuthentication();

// Quem está com "trocar senha" pendente só pode trocar a senha (ou sair).
app.Use(async (ctx, next) =>
{
    if (ctx.Items["trocarSenha"] is true && ctx.Request.Path.StartsWithSegments("/api") &&
        !ctx.Request.Path.StartsWithSegments("/api/me") &&
        !ctx.Request.Path.StartsWithSegments("/api/minha-senha") &&
        !ctx.Request.Path.StartsWithSegments("/api/logout") &&
        !(ctx.Request.Path.StartsWithSegments("/api/aparencia") && HttpMethods.IsGet(ctx.Request.Method)))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { erro = "Troque sua senha antes de continuar." });
        return;
    }
    await next();
});

app.UseAuthorization();

Endpoints.Mapear(app);
Aparencia.Mapear(app);

app.Run();
