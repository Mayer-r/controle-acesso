"use strict";
const $ = id => document.getElementById(id);
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const DIAS = [["Monday", "Segunda"], ["Tuesday", "Terça"], ["Wednesday", "Quarta"], ["Thursday", "Quinta"], ["Friday", "Sexta"], ["Saturday", "Sábado"], ["Sunday", "Domingo"]];
const TIPOS = { morador: "Morador", funcionario: "Funcionário", prestador: "Prestador", visitante: "Visitante" };

let REGRAS = [], PESSOAS = [], DISPS = [], OPS = [], ME = null, TIPOS_EV = [];
async function tiposEventos() {
  if (!TIPOS_EV.length) TIPOS_EV = await api("GET", "/api/eventos/tipos");
  return TIPOS_EV;
}
const nomeTipo = k => (TIPOS_EV.find(t => t.chave === k) || {}).nome || k;
const PERFIS = { admin: "Administrador", operador: "Operador", portaria: "Portaria" };
const pode = nivel => ME && (nivel === "portaria" || ME.perfil === "admin" || (nivel === "operador" && ME.perfil === "operador"));
let abaAtual = "inicio", timerEventos = null;

// ------------------------------------------------------------------ utilidades
function toast(t, tipo = "ok") {
  const s = $("toast");
  s.textContent = t;
  s.style.background = tipo === "ok" ? "#1a7f37" : tipo === "err" ? "#cf222e" : "#374151";
  s.style.display = "block";
  clearTimeout(s._t);
  s._t = setTimeout(() => s.style.display = "none", tipo === "err" ? 8000 : 3500);
}

async function api(metodo, url, corpo, ehForm) {
  const op = { method: metodo, headers: {} };
  if (corpo !== undefined) {
    if (ehForm) op.body = corpo;
    else { op.headers["Content-Type"] = "application/json"; op.body = JSON.stringify(corpo); }
  }
  const r = await fetch(url, op);
  if (r.status === 401 && url !== "/api/login") { mostrarLogin(); throw new Error("Sessão expirada. Entre novamente."); }
  let d = null;
  try { d = await r.json(); } catch { /* sem corpo */ }
  if (r.status === 403 && d && /troque sua senha/i.test(d.erro || "")) abrirTrocaSenha(true);
  if (!r.ok) throw new Error((d && d.erro) || ("Erro HTTP " + r.status));
  return d;
}

let _deb;
function debounce(fn) { clearTimeout(_deb); _deb = setTimeout(fn, 300); }

const fmtData = s => s ? new Date(s).toLocaleString("pt-BR", { dateStyle: "short", timeStyle: "short" }) : "";
const fmtDataSeg = s => s ? new Date(s).toLocaleString("pt-BR") : "";
const paraInput = s => s ? s.slice(0, 16) : "";
const deInput = v => v ? v + ":00" : null;

// ------------------------------------------------------------------ aparência (nome, logo, cores)
let APAR = null, APAR_SALVA = null;

function hexRgb(h) { const n = parseInt(h.slice(1), 16); return [n >> 16 & 255, n >> 8 & 255, n & 255]; }
function claro(h) {   // luminância relativa (WCAG): decide se o texto em cima vai preto ou branco
  const [r, g, b] = hexRgb(h).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b > 0.45;
}

function aplicarAparencia(c) {
  const st = document.documentElement.style;
  const cabClaro = claro(c.corCabecalho);
  st.setProperty("--pri", c.corPrimaria);
  st.setProperty("--pri-tx", claro(c.corPrimaria) ? "#111" : "#fff");
  st.setProperty("--cab", c.corCabecalho);
  st.setProperty("--cab-tx", cabClaro ? "#111827" : "#fff");
  st.setProperty("--cab-mut", cabClaro ? "rgba(17,24,39,.7)" : "rgba(255,255,255,.72)");
  st.setProperty("--cab-hov", cabClaro ? "rgba(0,0,0,.07)" : "rgba(255,255,255,.1)");
  st.setProperty("--cab-bd", cabClaro ? "rgba(0,0,0,.18)" : "rgba(255,255,255,.22)");
  document.querySelectorAll(".nome-sistema").forEach(el => el.textContent = c.nome);
  document.title = c.nome;
  const logo = c.logoUrl !== undefined ? c.logoUrl : (c.temLogo ? `/api/aparencia/logo?v=${c.versao}` : null);
  ["loginLogo", "topoLogo"].forEach(id => { $(id).classList.toggle("hide", !logo); if (logo) $(id).src = logo; });
  $("favicon").href = logo || "data:,";
}

(async () => {
  try { APAR = APAR_SALVA = await api("GET", "/api/aparencia"); aplicarAparencia(APAR); } catch { /* usa o padrão */ }
})();

function carregarAparencia() {
  APAR = { ...APAR_SALVA };
  $("apNome").value = APAR.nome;
  $("apPri").value = $("apPriTx").value = APAR.corPrimaria;
  $("apCab").value = $("apCabTx").value = APAR.corCabecalho;
  $("apMsg").innerHTML = "";
  previaAparencia();
}

function logoAtual() { return APAR.logoUrl !== undefined ? APAR.logoUrl : (APAR.temLogo ? `/api/aparencia/logo?v=${APAR.versao}` : null); }

function previaAparencia() {
  APAR.nome = $("apNome").value || "Controle de Acesso";
  APAR.corPrimaria = $("apPri").value;
  APAR.corCabecalho = $("apCab").value;
  aplicarAparencia(APAR);
  const logo = logoAtual();
  [["apLogoPrev", logo], ["apPrevLogo", logo]].forEach(([id, u]) => { $(id).classList.toggle("hide", !u); if (u) $(id).src = u; });
  $("apSemLogo").classList.toggle("hide", !!logo);
  $("apTirarLogo").classList.toggle("hide", !logo);
  $("apPrevNome").textContent = APAR.nome;
}

let logoNova = null;
function escolheuLogo(input) {
  const f = input.files[0];
  input.value = "";
  if (!f) return;
  if (!/^image\/(png|jpeg|webp)$/.test(f.type)) { $("apMsg").innerHTML = '<div class="erro">Use PNG, JPG ou WEBP.</div>'; return; }
  if (f.size > 5 * 1024 * 1024) { $("apMsg").innerHTML = '<div class="erro">Imagem muito grande (máx. 5 MB).</div>'; return; }
  logoNova = f;
  APAR.logoUrl = URL.createObjectURL(f);
  $("apMsg").innerHTML = "";
  previaAparencia();
}

async function removerLogo() {
  if (!confirm("Remover a logo?")) return;
  logoNova = null;
  APAR.logoUrl = null;
  previaAparencia();
}

async function salvarAparencia(ev) {
  ev.preventDefault();
  try {
    let r = await api("PUT", "/api/aparencia", { nome: $("apNome").value, corPrimaria: $("apPri").value, corCabecalho: $("apCab").value });
    if (logoNova) {
      const fd = new FormData(); fd.append("logo", logoNova);
      r = await api("POST", "/api/aparencia/logo", fd, true);
    } else if (APAR.logoUrl === null && APAR_SALVA.temLogo) {
      r = await api("DELETE", "/api/aparencia/logo");
    }
    logoNova = null;
    APAR_SALVA = r;
    carregarAparencia();
    toast("Aparência salva. Os outros usuários veem ao recarregar a página.");
  } catch (e) { $("apMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

function cancelarAparencia() { logoNova = null; carregarAparencia(); }

async function padraoAparencia() {
  if (!confirm("Voltar nome e cores para o padrão? (A logo é mantida.)")) return;
  try { APAR_SALVA = await api("POST", "/api/aparencia/padrao"); logoNova = null; carregarAparencia(); toast("Aparência restaurada."); }
  catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ login
function mostrarLogin() { $("telaApp").classList.add("hide"); $("telaLogin").classList.remove("hide"); $("lPwd").focus(); }

async function entrar(ev) {
  ev.preventDefault();
  $("lErro").innerHTML = "";
  try {
    const me = await api("POST", "/api/login", { usuario: $("lUser").value, senha: $("lPwd").value });
    $("lPwd").value = "";
    iniciar(me);
  } catch (e) { $("lErro").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

async function sair() { await api("POST", "/api/logout"); mostrarLogin(); }

async function iniciar(me) {
  ME = me;
  document.body.dataset.perfil = me.perfil;
  $("quem").textContent = `${me.nome} · ${PERFIS[me.perfil] || me.perfil}`;
  $("telaLogin").classList.add("hide");
  $("telaApp").classList.remove("hide");
  if (me.trocarSenha) { abrirTrocaSenha(true); return; }
  const botao = document.querySelector(`#nav button[data-t="${abaAtual}"]`);
  irPara(botao && getComputedStyle(botao).display !== "none" ? abaAtual : "inicio");
}

(async () => {
  try { iniciar(await api("GET", "/api/me")); } catch { mostrarLogin(); }
})();

// ------------------------------------------------------------------ navegação
$("nav").addEventListener("click", e => { if (e.target.dataset.t) irPara(e.target.dataset.t); });

function irPara(aba) {
  abaAtual = aba;
  document.querySelectorAll("#nav button").forEach(b => b.classList.toggle("on", b.dataset.t === aba));
  document.querySelectorAll("main > section").forEach(s => s.classList.toggle("hide", s.id !== "t-" + aba));
  clearInterval(timerEventos);
  if (aba === "inicio") { carregarInicio(); timerEventos = setInterval(carregarInicio, 10000); }
  if (aba === "pessoas") carregarPessoas();
  if (aba === "regras") carregarRegras();
  if (aba === "dispositivos") carregarDispositivos();
  if (aba === "eventos") { carregarEventos(); timerEventos = setInterval(carregarEventos, 5000); }
  if (aba === "fila") { carregarFila(); timerEventos = setInterval(carregarFila, 5000); }
  if (aba === "operadores") carregarOperadores();
  if (aba === "auditoria") carregarAuditoria();
  if (aba === "aparencia") carregarAparencia();
  else if (APAR_SALVA && APAR && APAR !== APAR_SALVA) { logoNova = null; APAR = APAR_SALVA; aplicarAparencia(APAR_SALVA); }   // saiu sem salvar
}

// ------------------------------------------------------------------ início
async function carregarInicio() {
  try {
    const [r, ev] = await Promise.all([api("GET", "/api/resumo"), api("GET", "/api/eventos?limite=10"), tiposEventos()]);
    const st = (n, t, cls = "") => `<div class="stat ${cls}"><b>${n}</b><span>${t}</span></div>`;
    $("stats").innerHTML =
      st(r.pessoasAtivas, `pessoas ativas (${r.pessoas} no total)`) +
      st(r.dispositivos, "dispositivos") +
      st(r.dispositivosComErro, "dispositivos com erro", r.dispositivosComErro ? "err" : "") +
      st(r.filaPendente, "itens aguardando sincronizar", r.filaPendente ? "warn" : "") +
      st(r.filaErro, "itens com erro", r.filaErro ? "err" : "") +
      st(r.eventosHoje, "acessos hoje") +
      st(r.negadosHoje, "negados hoje", r.negadosHoje ? "err" : "") +
      st(r.alertasPortaHoje, "alertas de porta hoje (forçada / aberta muito tempo)", r.alertasPortaHoje ? "err" : "");
    $("tbInicioEv").innerHTML = linhasEventos(ev) || '<tr><td class="mut">Nenhum evento ainda.</td></tr>';
  } catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ pessoas
async function carregarRegrasCache() { REGRAS = await api("GET", "/api/regras"); }

async function carregarPessoas() {
  try {
    if (!REGRAS.length) await carregarRegrasCache();
    PESSOAS = await api("GET", "/api/pessoas?busca=" + encodeURIComponent($("pBusca").value));
    const hoje = new Date();
    $("tbPessoas").innerHTML = PESSOAS.map(p => {
      let val = "";
      if (p.validoAte) {
        const venceu = new Date(p.validoAte) < hoje;
        val = `<span class="tag ${venceu ? "err" : ""}">até ${fmtData(p.validoAte)}</span>`;
      }
      return `<tr class="clic" onclick="editarPessoa(${p.id})">
        <td>${p.temFoto ? `<img class="av" src="/api/pessoas/${p.id}/foto?v=${encodeURIComponent(p.atualizadoEm)}" loading="lazy">` : '<span class="av"></span>'}</td>
        <td><b>${esc(p.nome)}</b> ${p.ativo ? "" : '<span class="tag err">inativo</span>'}</td>
        <td>${esc(p.employeeNo)}</td><td>${esc(p.unidade)}</td><td>${esc(TIPOS[p.tipo] || p.tipo)}</td>
        <td>${p.regra ? esc(p.regra) : '<span class="mut">24h</span>'}
          ${p.todosDispositivos ? "" : `<span class="tag warn" title="Acesso só em alguns dispositivos">${p.dispositivos.length} disp.</span>`}</td><td>${val}</td>
        <td>${p.veiculos.map(v => `<span class="placa">${esc(fmtPlaca(v.placa))}</span>`).join(" ")}
          ${p.cartoes.length ? `<span class="tag" title="${esc(p.cartoes.map(c => c.numero).join(", "))}">💳 ${p.cartoes.length}</span>` : ""}
          ${!p.temFoto && !p.cartoes.length ? '<span class="tag warn">sem foto nem cartão</span>' : !p.temFoto ? '<span class="tag">sem foto</span>' : ""}</td></tr>`;
    }).join("") || '<tr><td colspan="8" class="mut">Nenhuma pessoa encontrada.</td></tr>';
  } catch (e) { toast(e.message, "err"); }
}

let PED = null, fotoNova = null, P_CART = [], P_VEIC = [], P_DISPS = [], LISTA_DISPS = [];

function renderAcessos() {
  const todos = $("aTodos").checked;
  const ed = pode("operador");
  $("aLista").classList.toggle("off", todos);
  $("aLista").innerHTML = LISTA_DISPS.map(d => `<label><input type="checkbox" value="${d.id}" ${todos || P_DISPS.includes(d.id) ? "checked" : ""}
      ${ed ? "" : "disabled"} onchange="P_DISPS = [...document.querySelectorAll('#aLista input:checked')].map(c => +c.value); renderContAcessos()">
      <b>${esc(d.nome)}</b> <span class="mut">${esc(d.ip)}${d.ativo ? "" : " · desativado"}</span></label>`).join("")
    || '<span class="mut">Nenhum dispositivo cadastrado.</span>';
  renderContAcessos();
}
function renderContAcessos() {
  $("pnAcess").textContent = $("aTodos").checked ? "todos" : `${P_DISPS.length}/${LISTA_DISPS.length}`;
}

// ------------------------------------------------------------------ pessoa: abas, cartões, veículos
const fmtPlaca = p => /^[A-Z]{3}[0-9]{4}$/.test(p) ? p.slice(0, 3) + "-" + p.slice(3) : p;
const normPlaca = p => (p || "").toUpperCase().replace(/[^A-Z0-9]/g, "");

function abaPessoa(aba) {
  document.querySelectorAll("#pAbas button").forEach(b => b.classList.toggle("on", b.dataset.aba === aba));
  document.querySelectorAll("#dlgPessoa [data-painel]").forEach(p => p.classList.toggle("hide", p.dataset.painel !== aba));
}
$("pAbas").addEventListener("click", e => { const b = e.target.closest("button"); if (b) abaPessoa(b.dataset.aba); });

function msgPessoa(t) { $("pMsg").innerHTML = t ? `<div class="erro">${esc(t)}</div>` : ""; }

function addCartao() {
  const n = $("cNum").value.trim();
  if (!/^[0-9A-Za-z]{1,32}$/.test(n)) { msgPessoa("Número de cartão inválido (só letras e números, até 32)."); $("cNum").focus(); return false; }
  if (P_CART.some(c => c.numero === n) || P_VEIC.some(v => v.tag === n)) { msgPessoa(`O número ${n} já está nesta pessoa.`); return false; }
  P_CART.push({ numero: n, descricao: $("cDesc").value.trim() || null });
  $("cNum").value = ""; $("cDesc").value = ""; msgPessoa("");
  renderCartoes(); $("cNum").focus();
  return true;
}

function renderCartoes() {
  const ed = pode("operador");
  $("tbCart").innerHTML = P_CART.map((c, i) => `<tr><td><b>${esc(c.numero)}</b></td><td>${esc(c.descricao)}</td>
    <td style="text-align:right">${ed ? `<button type="button" class="dang" onclick="P_CART.splice(${i},1);renderCartoes()">Remover</button>` : ""}</td></tr>`).join("")
    || '<tr><td colspan="3" class="mut">Nenhum cartão.</td></tr>';
  $("pnCart").textContent = P_CART.length || "";
}

function addVeiculo() {
  const placa = normPlaca($("vPlaca").value);
  if (!/^[A-Z]{3}[0-9][A-Z0-9][0-9]{2}$/.test(placa)) { msgPessoa("Placa inválida (ex.: ABC1234 ou ABC1D23)."); $("vPlaca").focus(); return false; }
  if (P_VEIC.some(v => v.placa === placa)) { msgPessoa(`A placa ${placa} já está nesta pessoa.`); return false; }
  const tag = $("vTag").value.trim() || null;
  if (tag && !/^[0-9A-Za-z]{1,32}$/.test(tag)) { msgPessoa("TAG inválida (só letras e números, até 32)."); $("vTag").focus(); return false; }
  if (tag && (P_VEIC.some(v => v.tag === tag) || P_CART.some(c => c.numero === tag))) { msgPessoa(`O número ${tag} já está nesta pessoa.`); return false; }
  P_VEIC.push({ placa, marca: $("vMarca").value.trim() || null, modelo: $("vModelo").value.trim() || null, cor: $("vCor").value.trim() || null, tag });
  ["vPlaca", "vMarca", "vModelo", "vCor", "vTag"].forEach(id => $(id).value = ""); msgPessoa("");
  renderVeiculos(); $("vPlaca").focus();
  return true;
}

function renderVeiculos() {
  const ed = pode("operador");
  $("tbVeic").innerHTML = P_VEIC.map((v, i) => `<tr><td><span class="placa">${esc(fmtPlaca(v.placa))}</span></td>
    <td>${esc([v.marca, v.modelo].filter(Boolean).join(" "))}</td><td>${esc(v.cor)}</td><td>${esc(v.tag) || '<span class="mut">—</span>'}</td>
    <td style="text-align:right">${ed ? `<button type="button" class="dang" onclick="P_VEIC.splice(${i},1);renderVeiculos()">Remover</button>` : ""}</td></tr>`).join("")
    || '<tr><td colspan="5" class="mut">Nenhum veículo.</td></tr>';
  $("pnVeic").textContent = P_VEIC.length || "";
}

// Enter nos campos de cartão/veículo adiciona (em vez de salvar o formulário)
["cNum", "cDesc"].forEach(id => $(id).addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); addCartao(); } }));
["vPlaca", "vMarca", "vModelo", "vCor", "vTag"].forEach(id => $(id).addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); addVeiculo(); } }));

async function editarPessoa(id) {
  await carregarRegrasCache();
  fotoNova = null;
  PED = id ? PESSOAS.find(p => p.id === id) : null;
  $("pTit").textContent = PED ? "Editar pessoa" : "Nova pessoa";
  $("pNome").value = PED?.nome || "";
  $("pEmp").value = PED?.employeeNo || "";
  $("pDoc").value = PED?.documento || "";
  $("pUni").value = PED?.unidade || "";
  $("pTipo").value = PED?.tipo || "morador";
  $("pRegra").innerHTML = '<option value="">24h (padrão do equipamento)</option>' +
    REGRAS.map(r => `<option value="${r.id}">${esc(r.nome)}</option>`).join("");
  $("pRegra").value = PED?.regraId ?? "";
  $("pDe").value = paraInput(PED?.validoDe);
  $("pAte").value = paraInput(PED?.validoAte);
  $("pAtivo").checked = PED ? PED.ativo : true;
  P_CART = JSON.parse(JSON.stringify(PED?.cartoes || []));
  P_VEIC = JSON.parse(JSON.stringify(PED?.veiculos || []));
  ["cNum", "cDesc", "vPlaca", "vMarca", "vModelo", "vCor", "vTag"].forEach(id => $(id).value = "");
  renderCartoes(); renderVeiculos(); abaPessoa("dados");
  try { LISTA_DISPS = await api("GET", "/api/dispositivos"); } catch { LISTA_DISPS = []; }
  $("aTodos").checked = PED ? PED.todosDispositivos : true;
  $("aTodos").disabled = !pode("operador");
  P_DISPS = PED && !PED.todosDispositivos ? [...PED.dispositivos] : [];
  renderAcessos();
  $("pExcluir").classList.toggle("hide", !PED || !pode("operador"));
  const leitura = !pode("operador");
  $("pTit").textContent = leitura ? "Pessoa" : $("pTit").textContent;
  document.querySelectorAll("#dlgPessoa input, #dlgPessoa select").forEach(el => el.disabled = leitura);
  $("pSalvar").classList.toggle("hide", leitura);
  document.querySelector("#dlgPessoa .foto-box label.btn").classList.toggle("hide", leitura);
  $("pMsg").innerHTML = "";
  $("pSync").innerHTML = "";
  mostrarFoto(PED?.temFoto ? `/api/pessoas/${PED.id}/foto?v=${Date.now()}` : null);
  $("dlgPessoa").showModal();
  if (PED) carregarSyncPessoa(PED.id);
}

async function carregarSyncPessoa(id) {
  try {
    const s = await api("GET", `/api/pessoas/${id}/sync`);
    if (!s.length) return;
    $("pSync").innerHTML = '<div class="row" style="margin-top:12px;gap:6px"><span class="mut">Equipamentos:</span>' +
      s.map(x => `<span class="tag ${x.status === "Ok" ? "ok" : x.status === "Erro" ? "err" : "warn"}" title="${esc(x.ultimoErro || "")}">${esc(x.dispositivo)}: ${x.status === "Ok" ? "sincronizado" : x.status === "Erro" ? "erro" : "pendente"}</span>`).join("") + "</div>";
  } catch { /* opcional */ }
}

function mostrarFoto(url) {
  $("pFotoImg").classList.toggle("hide", !url);
  $("pFotoVazio").classList.toggle("hide", !!url);
  if (url) $("pFotoImg").src = url;
}

// Reduz a foto no navegador (máx. 640 px, JPEG) antes de enviar: o facial rejeita imagens grandes.
function escolheuFoto(input) {
  const f = input.files[0];
  input.value = "";
  if (!f) return;
  const img = new Image();
  img.onload = () => {
    const max = 640, k = Math.min(1, max / Math.max(img.width, img.height));
    const c = document.createElement("canvas");
    c.width = Math.round(img.width * k); c.height = Math.round(img.height * k);
    c.getContext("2d").drawImage(img, 0, 0, c.width, c.height);
    let q = 0.88;
    const tentar = () => c.toBlob(b => {
      if (b.size > 190 * 1024 && q > 0.5) { q -= 0.1; tentar(); return; }
      fotoNova = b;
      mostrarFoto(URL.createObjectURL(b));
    }, "image/jpeg", q);
    tentar();
    URL.revokeObjectURL(img.src);
  };
  img.onerror = () => toast("Não consegui abrir essa imagem.", "err");
  img.src = URL.createObjectURL(f);
}

async function salvarPessoa(ev) {
  ev.preventDefault();
  const corpo = {
    employeeNo: $("pEmp").value.trim() || null, nome: $("pNome").value, documento: $("pDoc").value,
    unidade: $("pUni").value, tipo: $("pTipo").value, regraId: $("pRegra").value ? +$("pRegra").value : null,
    validoDe: deInput($("pDe").value), validoAte: deInput($("pAte").value), ativo: $("pAtivo").checked,
    cartoes: P_CART, veiculos: P_VEIC,
    todosDispositivos: $("aTodos").checked, dispositivos: $("aTodos").checked ? [] : P_DISPS
  };
  if (!corpo.todosDispositivos && !corpo.dispositivos.length) {
    abaPessoa("acessos");
    $("pMsg").innerHTML = '<div class="erro">Marque pelo menos um dispositivo, ou "Todos os dispositivos". Para bloquear em todos, desmarque "Ativo" na aba Dados.</div>';
    return;
  }
  // digitou e esqueceu de clicar em "Adicionar"?
  if ($("cNum").value.trim() && !addCartao()) { abaPessoa("cartoes"); return; }
  if ($("vPlaca").value.trim() && !addVeiculo()) { abaPessoa("veiculos"); return; }
  if (PED && PED.ativo && !corpo.ativo && !confirm(`Desativar ${corpo.nome}? A pessoa será removida de todos os equipamentos.`)) return;
  if (PED && corpo.employeeNo && corpo.employeeNo !== PED.employeeNo &&
      !confirm("Trocar o ID remove a pessoa dos equipamentos com o ID antigo e cadastra com o novo. Continuar?")) return;
  $("pSalvar").disabled = true;
  try {
    const r = PED ? await api("PUT", "/api/pessoas/" + PED.id, corpo) : await api("POST", "/api/pessoas", corpo);
    if (fotoNova) {
      const fd = new FormData();
      fd.append("foto", fotoNova, "rosto.jpg");
      await api("POST", `/api/pessoas/${r.id}/foto`, fd, true);
    }
    $("dlgPessoa").close();
    toast("Salvo. Enviando para os equipamentos...");
    carregarPessoas();
  } catch (e) {
    $("pMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`;
    if (/placa|ve[ií]culo|TAG/.test(e.message)) abaPessoa("veiculos");
    else if (/cart[aã]o|número/i.test(e.message)) abaPessoa("cartoes");
  }
  finally { $("pSalvar").disabled = false; }
}

async function excluirPessoa() {
  if (!confirm(`Excluir ${PED.nome}? A pessoa será removida do sistema e de todos os equipamentos.`)) return;
  try { await api("DELETE", "/api/pessoas/" + PED.id); $("dlgPessoa").close(); toast("Pessoa excluída."); carregarPessoas(); }
  catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ regras
const vazio = h => !h || DIAS.every(([k]) => !(h[k] || []).length);

function grade(h) {
  return '<div class="sched">' + DIAS.map(([k, n]) => {
    const f = (h && h[k]) || [];
    return `<div><b>${n.slice(0, 3)}</b>${f.length ? f.map(x => x[0] + "–" + x[1]).join("<br>") : '<span class="vazio">sem acesso</span>'}</div>`;
  }).join("") + "</div>";
}

async function carregarRegras() {
  try {
    await carregarRegrasCache();
    $("listaRegras").innerHTML = REGRAS.map(r => `<div class="card"><div class="row">
      <b style="font-size:15px">${esc(r.nome)}</b><span class="tag">nº ${r.numeroEquipamento} no equipamento</span>
      <span class="tag">${r.pessoas} pessoa(s)</span><span class="sp"></span>
      <button class="so-admin" onclick="editarRegra(${r.id})">Editar</button></div>
      ${vazio(r.horarios) ? '<div class="erro">Sem nenhum horário: ninguém nesta regra consegue entrar.</div>' : grade(r.horarios)}</div>`).join("")
      || '<div class="card mut">Nenhuma regra ainda. Pessoas sem regra têm acesso 24h.</div>';
  } catch (e) { toast(e.message, "err"); }
}

let RED = null;

function editarRegra(id) {
  const r = id ? REGRAS.find(x => x.id === id) : null;
  const usados = REGRAS.map(x => x.numeroEquipamento);
  let livre = 2; while (usados.includes(livre)) livre++;
  RED = { id: r?.id, pessoas: r?.pessoas || 0, horarios: JSON.parse(JSON.stringify(r?.horarios || {})) };
  DIAS.forEach(([k]) => RED.horarios[k] = RED.horarios[k] || []);
  $("rTit").textContent = r ? "Editar regra" : "Nova regra";
  $("rNome").value = r?.nome || "";
  $("rNum").value = r?.numeroEquipamento || livre;
  $("rExcluir").classList.toggle("hide", !r);
  $("rMsg").innerHTML = r?.pessoas ? `<div class="alerta">${r.pessoas} pessoa(s) usam esta regra. As alterações valem para todas.</div>` : "";
  renderDias();
  $("dlgRegra").showModal();
}

function renderDias() {
  $("rDias").innerHTML = DIAS.map(([k, n]) => `<div class="dia"><b>${n}</b><div>${RED.horarios[k].map((f, i) =>
    `<span class="faixa"><input type="time" value="${f[0]}" onchange="RED.horarios['${k}'][${i}][0]=this.value"> até
     <input type="time" value="${f[1]}" onchange="RED.horarios['${k}'][${i}][1]=this.value">
     <button type="button" onclick="RED.horarios['${k}'].splice(${i},1);renderDias()">×</button></span>`).join("") || '<span class="mut">sem acesso</span>'}</div>
    <button type="button" ${RED.horarios[k].length >= 8 ? "disabled" : ""} onclick="RED.horarios['${k}'].push(['08:00','17:00']);renderDias()">+ faixa</button></div>`).join("");
}

function presetRegra(t) {
  if (t === "24h") DIAS.forEach(([k]) => RED.horarios[k] = [["00:00", "23:59"]]);
  if (t === "copiar") ["Tuesday", "Wednesday", "Thursday", "Friday"].forEach(k => RED.horarios[k] = JSON.parse(JSON.stringify(RED.horarios.Monday)));
  if (t === "limpar") DIAS.forEach(([k]) => RED.horarios[k] = []);
  renderDias();
}

async function salvarRegra(ev) {
  ev.preventDefault();
  if (vazio(RED.horarios) && !confirm("A regra ficará SEM NENHUM HORÁRIO: ninguém nela conseguirá entrar. Salvar mesmo assim?")) return;
  const corpo = { nome: $("rNome").value, numeroEquipamento: +$("rNum").value, horarios: RED.horarios };
  try {
    if (RED.id) await api("PUT", "/api/regras/" + RED.id, corpo); else await api("POST", "/api/regras", corpo);
    $("dlgRegra").close(); toast("Regra salva. Enviando para os equipamentos..."); carregarRegras();
  } catch (e) { $("rMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

async function excluirRegra() {
  if (!confirm("Excluir esta regra? Ela será desativada nos equipamentos.")) return;
  try { await api("DELETE", "/api/regras/" + RED.id); $("dlgRegra").close(); toast("Regra excluída."); carregarRegras(); }
  catch (e) { $("rMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

// ------------------------------------------------------------------ dispositivos
async function carregarDispositivos() {
  try {
    await tiposEventos();
    DISPS = await api("GET", "/api/dispositivos");
    if (pode("admin")) {
      const ips = await api("GET", "/api/dispositivos/ips-desconhecidos").catch(() => []);
      $("ipsDesc").innerHTML = ips.length ? `<div class="alerta" style="margin:0 0 12px">
        <b>Chegaram eventos de IP não cadastrado (foram descartados):</b>
        ${ips.map(i => `${esc(i.ip)} <span class="mut">(${i.qtd}×, último ${fmtDataSeg(i.quando)})</span>`).join(" · ")}<br>
        Se for um dos seus faciais, confira se o IP no cadastro dele está igual a esse.</div>` : "";
    }
    const recente = d => d.ultimoContato && (Date.now() - new Date(d.ultimoContato)) < 10 * 60000;
    $("listaDisp").innerHTML = DISPS.map(d => `<div class="card"><div class="row">
      <b style="font-size:15px">${esc(d.nome)}</b><span class="tag">${esc(d.ip)}${d.porta !== 80 ? ":" + d.porta : ""}</span>
      ${d.modelo ? `<span class="tag">${esc(d.modelo)}</span>` : ""}
      ${!d.ativo ? '<span class="tag">desativado</span>' : d.ultimoErro ? '<span class="tag err">com erro</span>' : recente(d) ? '<span class="tag ok">online</span>' : '<span class="tag">sem contato recente</span>'}
      <span class="sp"></span>
      <button class="so-admin" onclick="acaoDisp(${d.id},'testar')">Testar</button>
      <button onclick="acaoDisp(${d.id},'abrir-porta')">Abrir porta</button>
      <button class="so-admin" onclick="acaoDisp(${d.id},'sincronizar')">Sincronizar tudo</button>
      <button class="so-admin" onclick="acaoDisp(${d.id},'configurar-eventos')">Receber eventos</button>
      <button class="so-admin" onclick="acaoDisp(${d.id},'importar-eventos')">Importar 24h</button>
      <button class="so-admin" onclick="verBrutos(${d.id})">Ver o que chegou</button>
      <button class="so-admin" onclick="editarDispositivo(${d.id})">Editar</button></div>
      <div class="mut" style="margin-top:6px">Eventos: ${d.eventos.length === TIPOS_EV.length ? "todos" : d.eventos.map(nomeTipo).map(esc).join(", ")}
        · Cartões: ${d.enviarCartoes ? "sim" : "não"} · TAGs de veículo: ${d.enviarTags ? "sim" : "não"}</div>
      ${relogioHtml(d)}
      <div class="mut">Último evento recebido: ${d.ultimoEventoRecebido ? fmtDataSeg(d.ultimoEventoRecebido)
        : '<b style="color:var(--warn)">nenhum ainda</b> <span class="so-admin">(clique em "Receber eventos")</span>'}</div>
      <div class="mut">Último contato: ${d.ultimoContato ? fmtDataSeg(d.ultimoContato) : "nunca"}
      ${d.numeroSerie ? " · série " + esc(d.numeroSerie) : ""}</div>
      ${d.ultimoErro ? `<div class="erro">${esc(d.ultimoErro)}</div>` : ""}</div>`).join("")
      || '<div class="card mut">Nenhum dispositivo. Cadastre o primeiro facial.</div>';
  } catch (e) { toast(e.message, "err"); }
}

function fmtDuracao(seg) {
  seg = Math.abs(seg);
  const h = Math.floor(seg / 3600), m = Math.round((seg % 3600) / 60);
  return h ? `${h} h${m ? ` ${m} min` : ""}` : m ? `${m} min` : `${seg} s`;
}
function relogioHtml(d) {
  if (d.relogioDiferencaSeg == null) return "";
  if (Math.abs(d.relogioDiferencaSeg) <= 120)
    return `<div class="mut">Relógio: ok <span class="so-admin">(<a href="#" onclick="acaoDisp(${d.id},'acertar-relogio');return false">acertar mesmo assim</a>)</span></div>`;
  return `<div class="alerta" style="margin:8px 0 4px">Relógio do facial <b>${fmtDuracao(d.relogioDiferencaSeg)} ${d.relogioDiferencaSeg < 0 ? "atrasado" : "adiantado"}</b>.
    Os horários dos eventos dele estão sendo corrigidos pelo servidor, mas o certo é acertar o relógio.
    <button class="so-admin" style="margin-left:8px" onclick="acaoDisp(${d.id},'acertar-relogio')">Acertar relógio</button></div>`;
}

async function acaoDisp(id, acao) {
  const d = DISPS.find(x => x.id === id);
  try {
    if (acao === "abrir-porta") {
      if (!confirm(`Abrir a porta de "${d.nome}" agora?`)) return;
      await api("POST", `/api/dispositivos/${id}/abrir-porta`);
      toast("Comando de abertura enviado.");
    } else if (acao === "testar") {
      const r = await api("POST", `/api/dispositivos/${id}/testar`);
      toast(`Conectado: ${r.info.modelo || "modelo não informado"}`);
    } else if (acao === "sincronizar") {
      if (!confirm(`Reenviar todas as regras e pessoas para "${d.nome}"?`)) return;
      const r = await api("POST", `/api/dispositivos/${id}/sincronizar`);
      toast(`${r.pendentes} item(ns) na fila. Acompanhe em Sincronização.`);
    } else if (acao === "configurar-eventos") {
      const ip = prompt(`IP DESTE SERVIDOR que o facial deve chamar (deixe vazio para detectar automaticamente):`, "");
      if (ip === null) return;
      const r = await api("POST", `/api/dispositivos/${id}/configurar-eventos`, { ipServidor: ip });
      const teste = r.testeOk === true ? "o teste de conexão do facial com o servidor funcionou"
        : r.testeOk === false ? "ATENÇÃO: o teste de conexão do facial com o servidor FALHOU (firewall do servidor ou IP errado?)"
        : "este firmware não tem teste de conexão: gere um evento no facial e veja se aparece";
      alert(`"${d.nome}" ${r.acao}: vai enviar os eventos para ${r.ipServidor}:${r.porta} (destino ${r.slot}).\n\n` +
        `Teste: ${teste}.` + (r.outros ? `\n\nOutros destinos que já estavam no facial foram mantidos: ${r.outros}` : ""));
    } else if (acao === "acertar-relogio") {
      if (!confirm(`Acertar data, hora e fuso de "${d.nome}" pelo relógio deste servidor?`)) return;
      const r = await api("POST", `/api/dispositivos/${id}/acertar-relogio`);
      toast(Math.abs(r.diferencaSeg) <= 120 ? "Relógio acertado." : `Relógio enviado, mas ainda está ${fmtDuracao(r.diferencaSeg)} diferente. Confira o NTP do facial.`,
        Math.abs(r.diferencaSeg) <= 120 ? "ok" : "err");
    } else if (acao === "importar-eventos") {
      const r = await api("POST", `/api/dispositivos/${id}/importar-eventos?horas=24`);
      toast(`${r.encontrados} evento(s) no equipamento, ${r.novos} novo(s) importado(s)${r.ignorados ? `, ${r.ignorados} ignorado(s) pelo filtro de tipos` : ""}.`);
    }
  } catch (e) { toast(e.message, "err"); }
  carregarDispositivos();
}

let DED = null;

function marcarTipos(v) { document.querySelectorAll("#dEventos input").forEach(c => c.checked = v); }

async function editarDispositivo(id) {
  await tiposEventos();
  DED = id ? DISPS.find(d => d.id === id) : null;
  const marcados = DED ? DED.eventos : TIPOS_EV.map(t => t.chave);
  $("dEventos").innerHTML = TIPOS_EV.map(t =>
    `<label class="chk"><input type="checkbox" value="${esc(t.chave)}" ${marcados.includes(t.chave) ? "checked" : ""}> ${esc(t.nome)}</label>`).join("");
  $("dTit").textContent = DED ? "Editar dispositivo" : "Novo dispositivo";
  $("dNome").value = DED?.nome || "";
  $("dIp").value = DED?.ip || "";
  $("dPorta").value = DED?.porta || 80;
  $("dUser").value = DED?.usuario || "admin";
  $("dSenha").value = "";
  $("dSenha").placeholder = DED ? "(deixe vazio para manter)" : "";
  $("dAtivo").checked = DED ? DED.ativo : true;
  $("dCartoes").checked = DED ? DED.enviarCartoes : true;
  $("dTags").checked = DED ? DED.enviarTags : false;
  $("dExcluir").classList.toggle("hide", !DED);
  $("dMsg").innerHTML = "";
  $("dlgDisp").showModal();
}

async function salvarDispositivo(ev) {
  ev.preventDefault();
  const corpo = { nome: $("dNome").value, ip: $("dIp").value, porta: +$("dPorta").value || 80,
    usuario: $("dUser").value, senha: $("dSenha").value || null, ativo: $("dAtivo").checked,
    eventos: [...document.querySelectorAll("#dEventos input:checked")].map(c => c.value),
    enviarCartoes: $("dCartoes").checked, enviarTags: $("dTags").checked };
  if (!corpo.eventos.length) { $("dMsg").innerHTML = '<div class="erro">Marque pelo menos um tipo de evento.</div>'; return; }
  try {
    const d = DED ? await api("PUT", "/api/dispositivos/" + DED.id, corpo) : await api("POST", "/api/dispositivos", corpo);
    $("dlgDisp").close();
    if (!DED) {
      try { await api("POST", `/api/dispositivos/${d.id}/testar`); toast("Dispositivo cadastrado e conectado."); }
      catch (e) { toast("Cadastrado, mas o teste falhou: " + e.message, "err"); }
      if (confirm("Enviar agora todas as regras e pessoas cadastradas para este facial?\n\nAtenção: se ele for usado por outro sistema (ex.: Condfy), os dois vão sobrescrever um ao outro."))
        await api("POST", `/api/dispositivos/${d.id}/sincronizar`);
    } else toast("Dispositivo salvo.");
    carregarDispositivos();
  } catch (e) { $("dMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

async function excluirDispositivo() {
  if (!confirm(`Excluir "${DED.nome}" do sistema? (Nada é apagado no equipamento.)`)) return;
  try { await api("DELETE", "/api/dispositivos/" + DED.id); $("dlgDisp").close(); toast("Dispositivo excluído."); carregarDispositivos(); }
  catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ diagnóstico: o que chegou do facial
let BRUTO_DISP = null;
function verBrutos(id) {
  BRUTO_DISP = DISPS.find(d => d.id === id);
  $("bTit").textContent = `O que chegou de "${BRUTO_DISP.nome}" (${BRUTO_DISP.ip})`;
  $("dlgBrutos").showModal();
  carregarBrutos();
}
async function carregarBrutos() {
  try {
    const l = await api("GET", `/api/dispositivos/${BRUTO_DISP.id}/recebidos`);
    const cls = r => r.startsWith("registrado") ? "ok" : r.startsWith("heartbeat") ? "" : r.startsWith("duplicado") ? "" : "warn";
    const fmt = t => { try { return JSON.stringify(JSON.parse(t), null, 2); } catch { return t; } };
    $("bLista").innerHTML = l.map(b => `<details class="bruto"><summary><b>${fmtDataSeg(b.quando)}</b>
        <span class="tag ${cls(b.resultado)}">${esc(b.resultado)}</span></summary><pre>${esc(fmt(b.dados))}</pre></details>`).join("")
      || `<div class="alerta">Nada chegou deste facial desde que o sistema foi iniciado.<br>
          Clique em <b>Receber eventos</b> neste dispositivo e confira o IP cadastrado (avisos de "IP não cadastrado" aparecem no topo da tela de Dispositivos).</div>`;
  } catch (e) { $("bLista").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

// ------------------------------------------------------------------ eventos
const CLS_TIPO = { liberado: "ok", negado: "err", porta_forcada: "err", porta_tempo: "warn", remoto: "warn" };
function tagTipo(e) {
  const k = e.categoria || (e.liberado === true ? "liberado" : e.liberado === false ? "negado" : "outros");
  return `<span class="tag ${CLS_TIPO[k] || ""}">${esc(nomeTipo(k))}</span>`;
}

function linhasEventos(lista) {
  return lista.map(e => `<tr>
    <td>${fmtDataSeg(e.dataHora)}</td><td>${esc(e.nomePessoa) || '<span class="mut">—</span>'}</td>
    <td>${esc(e.employeeNo)}</td>
    <td>${e.cartaoNo ? `<span class="placa" title="Número do cartão/TAG">${esc(e.cartaoNo)}</span>` : ""}</td>
    <td>${tagTipo(e)} ${esc(e.descricao)}</td>
    <td>${esc(e.dispositivoNome)}</td></tr>`).join("");
}

async function carregarEventos() {
  try {
    await tiposEventos();
    const sel = $("eTipo");
    if (sel.options.length === 1) sel.insertAdjacentHTML("beforeend", TIPOS_EV.map(t => `<option value="${esc(t.chave)}">${esc(t.nome)}</option>`).join(""));
    const q = new URLSearchParams({ busca: $("eBusca").value, tipo: sel.value, limite: 300 });
    const lista = await api("GET", "/api/eventos?" + q);
    $("tbEventos").innerHTML = linhasEventos(lista) || '<tr><td colspan="6" class="mut">Nenhum evento. Em Dispositivos, use "Receber eventos" para o facial enviar em tempo real.</td></tr>';
  } catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ fila
async function carregarFila() {
  try {
    const f = await api("GET", "/api/fila");
    const item = j => `${j.tipo === "Pessoa" ? "Pessoa ID " : "Regra nº "}${esc(j.referencia)}`;
    $("tbFila").innerHTML = f.pendentes.map(j => `<tr>
      <td>${esc(j.dispositivo)}</td><td>${item(j)}</td>
      <td><span class="tag ${j.status === "Erro" ? "err" : "warn"}">${j.status}</span></td>
      <td>${j.tentativas}${j.status === "Pendente" && j.tentativas ? ` <span class="mut">(próxima ${fmtDataSeg(j.proximaTentativa)})</span>` : ""}</td>
      <td style="color:var(--err)">${esc(j.ultimoErro)}</td>
      <td><button onclick="reprocessar(${j.id})">Tentar agora</button></td></tr>`).join("")
      || '<tr><td colspan="6" class="mut">Tudo sincronizado.</td></tr>';
    $("tbFilaOk").innerHTML = f.recentes.map(j => `<tr><td>${esc(j.dispositivo)}</td><td>${item(j)}</td><td>${fmtDataSeg(j.concluidoEm)}</td></tr>`).join("")
      || '<tr><td colspan="3" class="mut">Nada ainda.</td></tr>';
  } catch (e) { toast(e.message, "err"); }
}

async function reprocessar(id) { try { await api("POST", `/api/fila/${id}/reprocessar`); carregarFila(); } catch (e) { toast(e.message, "err"); } }
async function reprocessarErros() { try { const r = await api("POST", "/api/fila/reprocessar-erros"); toast(`${r.reprocessados} item(ns) voltaram para a fila.`); carregarFila(); } catch (e) { toast(e.message, "err"); } }

// ------------------------------------------------------------------ operadores
async function carregarOperadores() {
  try {
    OPS = await api("GET", "/api/operadores");
    $("tbOps").innerHTML = OPS.map(o => `<tr class="clic" onclick="editarOperador(${o.id})">
      <td><b>${esc(o.nome)}</b> ${o.ativo ? "" : '<span class="tag err">inativo</span>'} ${o.trocarSenha ? '<span class="tag warn">troca de senha pendente</span>' : ""}</td>
      <td>${esc(o.usuario)}</td><td>${esc(PERFIS[o.perfil] || o.perfil)}</td>
      <td>${o.ultimoAcesso ? fmtDataSeg(o.ultimoAcesso) : '<span class="mut">nunca</span>'}</td>
      <td>${o.usuario === ME.usuario ? '<span class="tag">você</span>' : ""}</td></tr>`).join("");
  } catch (e) { toast(e.message, "err"); }
}

let OED = null;

function editarOperador(id) {
  OED = id ? OPS.find(o => o.id === id) : null;
  $("oTit").textContent = OED ? "Editar operador" : "Novo operador";
  $("oNome").value = OED?.nome || "";
  $("oLogin").value = OED?.usuario || "";
  $("oLogin").disabled = !!OED;
  $("oPerfil").value = OED?.perfil || "portaria";
  $("oSenha").value = "";
  $("oSenha").required = !OED;
  $("oSenhaLbl").textContent = OED ? "Nova senha (deixe vazio para manter)" : "Senha inicial*";
  $("oSenhaInfo").textContent = OED ? "Se preencher, o operador terá que trocar a senha no próximo acesso." : "No primeiro acesso, o operador é obrigado a trocar a senha.";
  $("oAtivo").checked = OED ? OED.ativo : true;
  $("oExcluir").classList.toggle("hide", !OED || OED.usuario === ME.usuario);
  $("oMsg").innerHTML = "";
  $("dlgOp").showModal();
}

async function salvarOperador(ev) {
  ev.preventDefault();
  const corpo = { login: $("oLogin").value, nome: $("oNome").value, perfil: $("oPerfil").value,
    senha: $("oSenha").value || null, ativo: $("oAtivo").checked };
  try {
    if (OED) await api("PUT", "/api/operadores/" + OED.id, corpo); else await api("POST", "/api/operadores", corpo);
    $("dlgOp").close(); toast("Operador salvo."); carregarOperadores();
  } catch (e) { $("oMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

async function excluirOperador() {
  if (!confirm(`Excluir o operador ${OED.usuario}? (O histórico de auditoria dele é mantido.)`)) return;
  try { await api("DELETE", "/api/operadores/" + OED.id); $("dlgOp").close(); toast("Operador excluído."); carregarOperadores(); }
  catch (e) { $("oMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}

// ------------------------------------------------------------------ auditoria
async function carregarAuditoria() {
  try {
    const l = await api("GET", "/api/auditoria?limite=500&busca=" + encodeURIComponent($("aBusca").value));
    $("tbAud").innerHTML = l.map(a => `<tr><td>${fmtDataSeg(a.dataHora)}</td><td>${esc(a.operador)}</td>
      <td>${/recusad|falhou/i.test(a.acao) ? `<span class="tag err">${esc(a.acao)}</span>` : esc(a.acao)}</td>
      <td>${esc(a.detalhe)}</td><td class="mut">${esc(a.ip)}</td></tr>`).join("")
      || '<tr><td colspan="5" class="mut">Nada registrado.</td></tr>';
  } catch (e) { toast(e.message, "err"); }
}

// ------------------------------------------------------------------ troca de senha
function abrirTrocaSenha(obrigatoria) {
  const d = $("dlgSenha");
  if (d.open) return;
  ["sAtual", "sNova", "sNova2"].forEach(id => $(id).value = "");
  $("sMsg").innerHTML = "";
  $("sObrig").classList.toggle("hide", !obrigatoria);
  $("sCancelar").classList.toggle("hide", obrigatoria);
  d.dataset.obrig = obrigatoria ? "1" : "";
  d.showModal();
}
$("dlgSenha").addEventListener("cancel", e => { if ($("dlgSenha").dataset.obrig) e.preventDefault(); });

async function trocarSenha(ev) {
  ev.preventDefault();
  if ($("sNova").value !== $("sNova2").value) { $("sMsg").innerHTML = '<div class="erro">As senhas novas não conferem.</div>'; return; }
  try {
    const me = await api("POST", "/api/minha-senha", { atual: $("sAtual").value, nova: $("sNova").value });
    const obrig = $("dlgSenha").dataset.obrig;
    $("dlgSenha").dataset.obrig = "";
    $("dlgSenha").close();
    toast("Senha alterada.");
    if (obrig) iniciar(me);
  } catch (e) { $("sMsg").innerHTML = `<div class="erro">${esc(e.message)}</div>`; }
}
