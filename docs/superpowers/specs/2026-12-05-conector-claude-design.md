# Conector do Claude (MCP) — Design

Subprojeto pedido pelo Gabriel em 05/12, **aguardando aprovação**. O objetivo é falar com o Claude (chat, app do celular, voz) e ele registrar no ProtocoloApp: check-in da manhã e da noite, marcações de Hoje, cardio e desvios da dieta. Também dá para perguntar como está o dia e o ciclo. O Claude ainda espelha cada registro na planilha "MeuProtocolo" (Google Sheets) pelo conector do Google Sheets da conta dele, sem código novo no servidor para isso.

Decisões do Gabriel (05/12):
- **Acesso por OAuth no próprio app:** ao conectar, o Claude abre a tela de login do ProtocoloApp. Não se usa token fixo na URL.
- **Gravar nos dois lugares:** no app e na aba Diário da planilha.
- **Ferramentas:** check-in manhã e noite, marcar itens de Hoje, desvios da dieta, consultar o dia e o ciclo. O treino continua vindo só do Hevy.

## Regras que valem para tudo

- **O conector é mais um aparelho.** Toda escrita passa pelas mesmas regras do sync: validação do payload, last-write-wins, versão nova, lock do usuário e os mesmos ids determinísticos do front. Os aparelhos recebem pelo pull normal, sem nada novo no front para isso.
- **Nenhum dado real no repositório**, nem em testes, fixtures ou exemplos.
- **Conteúdo de domínio nunca em log**, nem argumentos nem resultados das ferramentas. O log guarda só o nome da ferramenta, o status, a duração e contagens. O mesmo vale para o OAuth: nunca códigos, tokens, senhas ou `code_verifier`.
- **Fora de `/api` e fora do `openapi.json`:** `/mcp`, `/oauth/*` e `/.well-known/*`. A única rota nova sob `/api` é a de Conexões (seção 2.6), que entra no OpenAPI.
- **Desligado por padrão:** sem `Mcp__Enabled=true`, `/mcp`, `/oauth/*` e os `/.well-known` respondem 404. O deploy da branch não muda nada até a variável ser ligada.
- **Visual sóbrio, clínico**, na tela de login do OAuth e em Conexões.

## 1. Visão geral

```
Claude (servidores da Anthropic)
  │  1. descobre:  GET /mcp → 401 + WWW-Authenticate (resource_metadata)
  │                GET /.well-known/oauth-protected-resource
  │                GET /.well-known/oauth-authorization-server
  │  2. registra:  POST /oauth/register        (DCR, cliente público)
  │  3. login:     GET/POST /oauth/authorize   (navegador do Gabriel, e-mail e senha do app)
  │  4. token:     POST /oauth/token           (authorization_code + PKCE S256; refresh_token)
  └─ 5. usa:       POST /mcp  (Streamable HTTP, stateless, Bearer JWT com aud = {base}/mcp)
```

- **Pacote:** `ModelContextProtocol.AspNetCore`, o SDK oficial em C#. A versão fica fixada em `Directory.Packages.props`. Quem implementa confere a versão estável mais nova no NuGet e a API no repositório `modelcontextprotocol/csharp-sdk` (amostra `samples/ProtectedMcpServer`).
- **Transporte:** Streamable HTTP em modo **stateless** (`HttpServerSessionMode.Stateless`), mapeado com `app.MapMcp("/mcp").RequireAuthorization(...)`. O servidor não faz pedidos ao cliente (sampling, elicitation).
- **Servidor de autorização:** feito no próprio app, mínimo, para um usuário só, sobre o que já existe: Identity, `TokenService`, chave de assinatura e rate limit. Não entra biblioteca de servidor OAuth.
- **O que o Claude suporta** (documentação de conectores do Claude, consultada em 05/12): especificações de autorização MCP 2025-03-26, 2025-06-18 e 2025-11-25, DCR, refresh de token e callback `https://claude.ai/api/mcp/auth_callback`.

## 2. Autorização (OAuth 2.1)

### 2.1 Metadados

- **`GET /.well-known/oauth-protected-resource`** (RFC 9728), gerado pelo `AddMcp(...)` do SDK:
  - `resource = {base}/mcp`;
  - `authorization_servers = [{base}]`;
  - `scopes_supported = ["protocolo"]`;
  - `bearer_methods_supported = ["header"]`.

  Também responde em `/.well-known/oauth-protected-resource/mcp`, porque clientes da especificação 2025-06-18 procuram pelo caminho do recurso.
- **`GET /.well-known/oauth-authorization-server`** (RFC 8414):
  - `issuer = {base}`;
  - `authorization_endpoint`, `token_endpoint`, `registration_endpoint`, `revocation_endpoint`;
  - `response_types_supported = ["code"]`;
  - `grant_types_supported = ["authorization_code", "refresh_token"]`;
  - `code_challenge_methods_supported = ["S256"]`;
  - `token_endpoint_auth_methods_supported = ["none"]`;
  - `scopes_supported = ["protocolo"]`.
- **401 em `/mcp`** sem token válido: `WWW-Authenticate: Bearer resource_metadata="{base}/.well-known/oauth-protected-resource"`, que é o challenge do esquema `Mcp` do SDK.
- `{base}` vem de `Mcp__PublicBaseUrl` (produção `https://protocolo.frauchesgabriel.work`; na prévia de cada PR, a URL da prévia). Não se deduz do `Host` da requisição.

### 2.2 Registro dinâmico — `POST /oauth/register` (RFC 7591)

- Só **cliente público**: `token_endpoint_auth_method = "none"`. Qualquer outro valor → 400 `invalid_client_metadata`.
- **Toda `redirect_uri` precisa estar na lista** `Mcp__AllowedRedirectUris`. O padrão é `https://claude.ai/api/mcp/auth_callback` e `https://claude.com/api/mcp/auth_callback`. Fora dela → 400 `invalid_redirect_uri`. É isso que impede outro site de usar o login do app para obter tokens.
- `client_name` de até 100 caracteres (padrão "Cliente MCP"); `grant_types` e `response_types`, se vierem, só os suportados.
- Resposta 201: `client_id` (aleatório, 32 bytes em base64url), `client_id_issued_at` e os metadados aceitos.
- **Limites:** rate limit por IP (política nova `OAuthRegister`, 10 por hora) e no máximo 20 clientes vivos. Acima disso → 400 `too_many_clients`; os mais antigos sem uso há 30 dias são removidos antes de recusar.

### 2.3 Autorização — `GET` e `POST /oauth/authorize`

- **Parâmetros:**
  - `response_type=code`;
  - `client_id`;
  - `redirect_uri`, igual a uma registrada;
  - `code_challenge` com `code_challenge_method=S256`, obrigatório;
  - `state`;
  - `scope`, opcional: só `protocolo`, e o padrão é `protocolo`;
  - `resource` (RFC 8707), opcional: se vier, precisa ser `{base}/mcp`.
- **Erros:** `client_id` desconhecido ou `redirect_uri` que não confere → página de erro, **sem redirecionar**. Os demais erros redirecionam para a `redirect_uri` com `error=` e o `state`, como manda a RFC 6749.
- **Página (GET):** HTML renderizado no servidor, em pt-BR, sem JavaScript, com o visual do app.
  - Título "Conectar o Claude ao ProtocoloApp".
  - Texto: "O Claude poderá ver o seu dia e o ciclo e registrar check-ins, marcações, cardio e desvios da dieta. Você pode desconectar a qualquer momento em Configurações → Conexões."
  - Campos e-mail e senha; botões **Permitir** e **Cancelar**.
  - Cabeçalhos: `Content-Security-Policy: default-src 'none'; style-src 'self'; form-action 'self'; frame-ancestors 'none'`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Cache-Control: no-store`.
- **POST:**
  - Antiforgery do ASP.NET no formulário.
  - Credenciais conferidas **exatamente como em `/api/auth/login`**: mesmo custo quando o e-mail não existe, lockout do Identity e a política `AuthPolicy`. A lógica vai para um serviço comum (`CredentialChecker`) usado pelas duas rotas.
  - Senha errada → a mesma página com "E-mail ou senha inválidos."
  - Sucesso → código de autorização (32 bytes aleatórios; guardado só como SHA-256; validade de 5 min; uso único; ligado a cliente, `redirect_uri`, `code_challenge`, usuário, escopo e recurso) e 302 para `redirect_uri?code=…&state=…`.
  - **Cancelar** → `error=access_denied`.

### 2.4 Token — `POST /oauth/token` (form)

- **`grant_type=authorization_code`** com `client_id`, `code`, `redirect_uri` e `code_verifier`:
  - confere hash, validade, cliente e `redirect_uri`, e `BASE64URL(SHA256(code_verifier)) == code_challenge`;
  - gasta o código com um `UPDATE` condicional (`used_at` nulo);
  - um **código reutilizado** revoga a família de refresh emitida com ele e responde `invalid_grant`.
- **Resposta:** `access_token`, `token_type=Bearer`, `expires_in`, `refresh_token`, `scope`, com `Cache-Control: no-store`.
- **Access token:** JWT com o mesmo emissor e a mesma chave do app, mas `aud = {base}/mcp`, `scope = protocolo` e `client_id`. Vale **60 min**: o Claude renova sozinho, e a sessão do app continua com 15.
- **`grant_type=refresh_token`** com `client_id` e `refresh_token`: usa `TokenService.RotateAsync`, com as mesmas regras de rotação, detecção de reuso e janela de 60 s. A família precisa pertencer ao `client_id` informado; senão → `invalid_grant`, sem revogar nada. O refresh vale 30 dias, como no app.
- **Erros:** JSON da RFC 6749 (`invalid_request`, `invalid_grant`, `invalid_client`, `unsupported_grant_type`, `invalid_scope`), status 400. Rate limit por IP com a política `AuthPolicy`.

### 2.5 Revogação e esquemas

- **`POST /oauth/revoke`** (RFC 7009): revoga a família do refresh token informado. Token desconhecido → 200 (não revela nada).
- **Dois esquemas JWT:**
  - o atual (padrão, `aud` do app) continua sendo o de `/api`;
  - um novo, `McpBearer`, valida `aud = {base}/mcp` e é o único aceito em `/mcp`.

  Assim, um token do app não abre `/mcp` e um token do conector não abre `/api` (os dois casos ganham teste).
- **Tabelas** (migration `OAuthConnector`). Nenhuma é entidade de sync: não vão para o pull.
  - `oauth_clients`: `id`, `client_id` (único), `client_name`, `redirect_uris` (`text[]`), `created_at`, `last_used_at`, `revoked_at`.
  - `oauth_authorization_codes`: `id`, `code_hash` (único), `oauth_client_id`, `user_id`, `redirect_uri`, `code_challenge`, `scope`, `resource`, `expires_at`, `used_at`, `refresh_family_id`.
  - `refresh_tokens`: coluna nova `oauth_client_id`, nula e com FK. Nula = sessão do app. O logout do app não mexe nas famílias do conector, e vice-versa.
- **Limpeza:** códigos vencidos há mais de 1 dia saem na própria rotina de emissão de código, que é barata e dispensa um serviço novo.

### 2.6 Conexões (app)

- **Configurações → Conexões:** a lista dos clientes com família viva, com nome ("Claude"), "Conectado em" e "Último uso", e o botão **Desconectar** (com confirmação).
- **`GET /api/oauth/connections`** e **`DELETE /api/oauth/connections/{id}`**: o DELETE revoga as famílias daquele cliente e marca `revoked_at`. Um cliente revogado não troca mais código nem refresh.
- Sem cliente conectado: "Nenhum app conectado." Só online (não entra no sync).

## 3. Servidor MCP

- **Identidade:** nome `protocoloapp`, título "ProtocoloApp".
- **Instruções do servidor** (pt-BR, curtas):
  - datas em America/Sao_Paulo; sem data = hoje;
  - antes de marcar itens, chame `get_day` para saber as chaves;
  - o treino vem do Hevy e não se marca aqui;
  - check-in parcial é permitido (só água ou observação na noite).
- **Rate limit:** 60 chamadas por minuto por usuário (política nova `Mcp`).
- **Resultado de cada ferramenta:** `structuredContent` (JSON, com `outputSchema` declarado) mais um texto curto em pt-BR. Erro de regra → `isError: true`, com mensagem pt-BR e um código estável (`future_date`, `too_old`, `unknown_target`, `invalid_reason`, `not_found`, `invalid_payload:<campo>`, `rejected:<código do sync>`).
- **Datas:** `date` é opcional (`yyyy-MM-dd`) e o padrão é hoje no fuso do servidor.
  - Data futura → `future_date`.
  - Mais de `Mcp__MaxDaysBack` dias atrás (padrão 35) → `too_old`. É um freio contra corrigir o dia errado por engano; o app continua sem limite.
- **Anotações MCP:**
  - `readOnlyHint` nas de consulta;
  - `idempotentHint` em `mark_targets`, nos check-ins e no cardio (ids determinísticos);
  - `destructiveHint` em `remove_diet_deviation` e no status `clear`.

### 3.1 Ferramentas

| Ferramenta | Tipo | O que faz |
| --- | --- | --- |
| `get_day` | leitura | O plano da data com o estado de cada item, o check-in, os desvios e a adesão do dia |
| `get_cycle_summary` | leitura | O ciclo do protocolo: datas, dias até a atualização e os números do ciclo |
| `mark_targets` | escrita | Marca refeições e itens do protocolo: Feito, Parcial, Não fiz ou limpar |
| `save_morning_checkin` | escrita | Check-in da manhã: sono, disposição ao acordar, intestino e peso opcional |
| `save_evening_checkin` | escrita | Check-in da noite, completo ou só água/observação |
| `log_cardio` | escrita | Cardio do dia, com minutos, motivo e observação |
| `add_diet_deviation` | escrita | Registra o que se comeu fora do plano |
| `remove_diet_deviation` | escrita | Apaga um desvio pelo id |

**`get_day(date?)`** devolve:

```jsonc
{
  "date": "2026-01-31",
  "day_type": "training",            // training | off | none
  "workout_day_key": "A",            // null fora de dia de treino
  "targets": [
    {
      "type": "meal",                // meal | protocol_item | cardio | workout | checkin
      "key": "ref1",
      "label": "REF 1",
      "category": null,              // supplement | compound | hormone | thermogenic | sleep_optional (só protocol_item)
      "time": "07:00",               // null sem horário
      "status": "done",              // done | partial | missed | pending
      "reason": null,
      "note": null
    }
  ],
  "checkin": {
    "morning": { "sleep_quality": 4, "energy_wake": 3, "bowel": "normal", "weight_kg": 80.4 },   // null se não salvo
    "evening": { "energy_day": 4, "anxiety": 2, "water_l": 2.5, "stress": 3, "mood": 4, "note": "..." },
    "cardio": { "done": true, "minutes": 30 }
  },
  "deviations": [{ "id": "…", "meal_key": null, "time": "15:30", "description": "…", "quantity": "1 fatia" }],
  "diet_adherence_pct": 87.5,        // (feito + 0,5 × parcial) ÷ (refeições do dia + desvios); null sem refeições nem desvios
  "day_progress_pct": 72.0           // o anel do dia (Parcial vale meio), mesma regra de dayScore
}
```

- Plano e estados vêm de um `DayPlanLoader`, que é o `BuildDayAsync` do `ReminderScheduler` extraído sem mudar comportamento, e de `adherence_log`, `daily_checkin` e `diet_deviation` da data.
- A regra dos check-ins feitos é a de `AddCheckinPartsDoneAsync`: parte salva conta como feita, e o log legado `checkin` conta como noite.
- `diet_adherence_pct` e `day_progress_pct` replicam `frontend/src/domain/progress.ts` (`dayScore` e `buildDayInfo`). Para os dois lados não divergirem, entra uma fixture compartilhada (`fixtures/day-score-cases.json`), rodada pelos testes do front e do back, como já acontece com `schedule-cases.json`.

**`get_cycle_summary()`** reaproveita `UpdateMetricsLoader` e `AdherenceMetrics` do ciclo aberto e devolve:
- `phase_name`, `cycle_start`, `update_date`, `days_to_update`, `status` (`open` | `sent`);
- `diet_adherence_pct`, `protocol_items_adherence_pct`;
- `workouts_done`, `workouts_planned`, `cardio_done`, `cardio_planned`;
- `checkins_complete`, `weight_first_kg`, `weight_last_kg`.

Sem protocolo ativo → `structuredContent` com `status: "no_protocol"` e o texto "Nenhum protocolo ativo."

**`mark_targets(date?, marks[1..30])`**, em que cada marca é `{ target_type: meal | protocol_item, target_key, status: done | partial | missed | clear, reason?, note? }`:
- `target_key` precisa existir nos alvos daquela data (mesmo `DayPlanner`). Senão → `unknown_target`, com a lista das chaves válidas no texto, para o Claude corrigir sozinho.
- `reason` segue `AdherenceLog.IsReasonAllowed`: só em `partial` ou `missed`; `ran_out` ("Acabou") só para `protocol_item`.
- id = `AdherenceIds.For(user, date, type, key)`, o mesmo do aparelho. `clear` vira um delete.
- Cardio, treino e check-in não entram aqui: cardio tem ferramenta própria, treino vem do Hevy e check-in também tem as suas. Pedido assim → `unknown_target` com essa explicação.
- O resultado vem por marca: `applied`, `stale` ou `rejected` com o código.

**`save_morning_checkin(date?, sleep_quality, energy_wake, bowel, weight_kg?)`** espelha `saveMorningAndMark`:
- `daily_checkin` com `parts: ["morning"]` (id = `CheckinIds.For(user, date)`, gêmeo de `checkinIdForDate`) e `adherence_log` `checkin`/`checkin_morning`/`done`, no **mesmo lote**;
- `weight_kg` omitido **mantém o peso já salvo**, porque a parte é sobrescrita inteira (ver mesclagem abaixo).

**`save_evening_checkin(date?, energy_day?, anxiety?, water_l?, stress?, mood?, note?)`** espelha `saveEveningAndMark`:
- Com `energy_day` ou `anxiety` → check-in completo (`energy_day`, `anxiety` e `water_l` obrigatórios depois da mesclagem) e a marca `checkin_evening` `done`.
- Só água e/ou observação → parte parcial e **sem marca**, como faz o app.

**Mesclagem (as duas partes):** a parte enviada substitui todos os seus campos, nulos inclusive (regra do `DailyCheckinPayload`). Por isso a ferramenta lê a parte salva e preenche com ela todo campo que não veio na chamada. Exemplo: "bebi mais meio litro" → o Claude lê `water_l` em `get_day`, soma e chama só com `water_l`; notas e escalas continuam. Para apagar um campo, o argumento vem com `null` explícito.

**`log_cardio(date?, status: done | partial | missed | clear, minutes?, reason?, note?)`** espelha `setCardio`:
- `adherence_log` `cardio`/`cardio`;
- e, fora de `partial`, `daily_checkin` com `parts: ["cardio"]`: `done` → feito com minutos (`minutes` omitido mantém os salvos); `missed` → não feito; `clear` → sem resposta, e sem criar linha se não havia.

**`add_diet_deviation(date?, description, meal_key?, time?, quantity?)`** cria `diet_deviation` com id novo e devolve o `id`. `meal_key`, se vier, precisa ser uma refeição do dia.

**`remove_diet_deviation(id)`**: delete do desvio. Id de outro usuário ou inexistente → `not_found`.

### 3.2 Como as escritas acontecem

- **`SyncPushService`:** o laço de `PushEndpoint` (transação, lock do usuário, savepoint por mudança, regra de relógio, `ChangeTracker.Clear`) vira um serviço com escopo. O `PushEndpoint` passa a chamá-lo, sem mudar comportamento (os testes de integração do sync seguram isso). As ferramentas montam `SyncChange` e chamam o mesmo serviço. Assim, cada ferramenta é um lote atômico do ponto de vista do usuário: check-in e marca entram juntos ou nenhum entra.
- **`ClientUpdatedAt`** = agora no servidor, truncado em microssegundos. O conector se comporta como um aparelho que gravou neste instante; uma mudança posterior feita no celular ganha, como sempre.
- **`CheckinIds.For`:** UUID v5 de `{userId}:daily_checkin:{yyyy-MM-dd}` no `CHECKIN_NAMESPACE`, com `AdherenceIds.NameBased`. Uma fixture `fixtures/id-cases.json`, gerada pelas funções de `frontend/src/data/ids.ts`, confere os dois lados (check-in e marca).
- **Desvios:** id aleatório (v7 no servidor; o front usa v4, e as duas versões convivem).

## 4. Espelho na planilha (feito pelo Claude, fora do servidor)

- **Sem código no servidor.** Depois de cada gravação bem-sucedida, o Claude chama `get_day` da data e atualiza a linha daquela data na aba **Diário** da planilha MeuProtocolo, pelo conector do Google Sheets. A linha é achada pela coluna Data (`dd/MM/yyyy`) e criada no fim se faltar.
- **Limite aceito:** o que for marcado direto no app não vai para a planilha. Ela vira o espelho do que foi dito ao Claude. Um espelho completo pelo servidor (conta de serviço do Google) fica fora deste subprojeto.
- **Padronização:** uma skill no Claude da conta ("registrar-protocolo") descreve o mapeamento abaixo. Ela não entra no repositório.

| Coluna do Diário | Origem (`get_day`, depois de gravar) |
| --- | --- |
| Peso (kg) | `checkin.morning.weight_kg` |
| Dieta - Aderência (%) | `diet_adherence_pct` |
| Dieta - Refeições erradas (qtd) | refeições `partial` ou `missed` + número de desvios |
| Dieta - O que errou | motivos e notas dessas refeições + descrições dos desvios |
| Treino - Fez? | alvo `workout`: `done` → Sim; `missed` → Não; pendente → vazio |
| Treino - Divisão/Tipo | `workout_day_key` |
| Cardio - Fez? | `checkin.cardio`: Sim (minutos) / Não |
| Manipulados - Tomou tudo? / O que faltou | itens `compound` do dia |
| Hormônios - Aplicou tudo? / O que faltou | itens `hormone` do dia |
| Termogênico/Tireoidiano - Tomou? | itens `thermogenic` do dia |
| Qualidade do sono (1-5) | `sleep_quality` |
| Intestino (1-5) | `bowel`, em texto (normal, solto, preso) |
| Psicológico (1-5) | `mood` |
| Disposição (1-5) | `energy_day` (ou `energy_wake` quando só há manhã) |
| Água (L) | `water_l` |
| Notas gerais | `checkin.evening.note` |

Treino - Aderência, Treino - O que mudou, Cardio - Intensidade e Sono (h) ficam vazios, salvo quando o Gabriel disser na conversa: o app não guarda esses dados.

## 5. Configuração (Coolify)

| Variável | Padrão | Para que serve |
| --- | --- | --- |
| `Mcp__Enabled` | `false` | Liga `/mcp`, `/oauth/*` e os `/.well-known` |
| `Mcp__PublicBaseUrl` | — | Obrigatória com o conector ligado (falha na partida sem ela). Produção: `https://protocolo.frauchesgabriel.work` |
| `Mcp__AllowedRedirectUris__0`, `__1`… | os dois callbacks do Claude | Lista de `redirect_uri` aceitas no registro |
| `Mcp__MaxDaysBack` | `35` | Quantos dias para trás as ferramentas aceitam |
| `Mcp__AccessTokenMinutes` | `60` | Validade do access token do conector |

**Cloudflare:** `/mcp`, `/oauth/*` e `/.well-known/*` não podem ter cache nem desafio de bot ("Bot Fight Mode", WAF gerenciado), porque `register`, `token` e `/mcp` são chamados pelos servidores da Anthropic, não pelo navegador. Se houver regra assim na zona, abrir exceção para esses caminhos. A página `/oauth/authorize` abre no navegador do Gabriel.

## 6. Como conectar (depois do deploy)

1. No Coolify, ligar `Mcp__Enabled=true` com `Mcp__PublicBaseUrl` e fazer o deploy.
2. Em claude.ai → Configurações → Conectores → **Adicionar conector personalizado**, informar a URL `https://protocolo.frauchesgabriel.work/mcp`.
3. **Conectar** → abre a tela do ProtocoloApp → e-mail e senha → **Permitir**.
4. Ligar o conector na conversa. Os conectores da conta valem também no app do celular.

## 7. Testes

- **Unitários:**
  - PKCE S256 (vetor da RFC 7636);
  - lista de `redirect_uri`;
  - `CheckinIds`/`AdherenceIds` contra `fixtures/id-cases.json`;
  - adesão e anel contra `fixtures/day-score-cases.json`;
  - mesclagem das partes do check-in;
  - validação de datas (`future_date`, `too_old`).
- **Integração** (Testcontainers, `ApiFactory`, `Mcp__Enabled=true`):
  - fluxo completo: 401 com `resource_metadata` → metadados → registro → GET/POST authorize → token → `get_day` → refresh → reuso de refresh derruba a família → revoke;
  - recusas: código reutilizado, `code_verifier` errado, `redirect_uri` diferente, `redirect_uri` fora da lista no registro, `resource` errado, senha errada com lockout;
  - token do app recusado em `/mcp` e token do conector recusado em `/api`;
  - cada ferramenta no caminho feliz e com erro de regra; o pull de um "aparelho" recebe a linha com o mesmo id (marca e check-in) e o lote do check-in é atômico;
  - `Mcp__Enabled=false` → 404 nas rotas novas;
  - Conexões: lista, Desconectar e refresh recusado depois.
- **Cliente MCP nos testes:** o cliente do próprio SDK (`HttpClientTransport`) apontado para o `TestServer`.
- **Front:** teste da tela Conexões (lista vazia, lista, desconectar) e a fixture `day-score-cases.json` no Vitest.
- **Real, antes do merge:** conectar o claude.ai à **prévia do PR**, com `Mcp__PublicBaseUrl` da prévia e Cloudflare fora do caminho, e rodar `get_day` e um check-in.

## 8. Fora do escopo

- Registrar treino pelo chat (fica no Hevy), fotos e envio da atualização pelo chat.
- Espelho da planilha feito pelo servidor.
- Sequência, metas da semana e medalhas no `get_day`.
- Escopos finos (só leitura × escrita) e mais de um usuário.

## 9. Riscos

- **Fluxo OAuth do claude.ai com servidor próprio:** há relatos públicos, no repositório `anthropics/claude-ai-mcp`, de falhas na troca do código. Por isso o teste real com a prévia do PR acontece cedo (logo depois da tarefa do OAuth), não no fim.
- **Dados de saúde saem do app** quando o Gabriel pergunta: as respostas das ferramentas levam ao Claude os nomes dos itens do protocolo. É a troca aceita ao conectar. O texto da tela de autorização diz o que o Claude passa a ver.
