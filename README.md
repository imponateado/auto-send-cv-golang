# API Go de Match Automático de Vagas

Uma API REST em Go, com **Clean Architecture**, que monitora grupos de WhatsApp em busca de vagas de emprego, indexa cada mensagem como uma vaga e faz o match automático contra o currículo de um candidato — disparando a candidatura por e-mail ou WhatsApp quando uma LLM confirma a compatibilidade.

## Início rápido

**O que precisa estar pronto antes:**
- Chave de API do [Gemini](https://aistudio.google.com/apikey) e/ou do DeepSeek. É a LLM que confirma os matches e lê as vagas postadas como imagem.
- [Ollama](https://ollama.com) rodando com o modelo de embedding baixado: `ollama pull nomic-embed-text`.
- Um número de WhatsApp que participe dos grupos de vagas.

**1. Subir o servidor**

- **Windows:** dois cliques em `dois cliques aqui.cmd`. Na primeira vez ele cria o `.env` e abre no Bloco de Notas para você preencher as chaves. Se não houver Go instalado, baixa um portátil em `.tools\` (nada é instalado no sistema). Depois compila, sobe a API e abre o navegador.
- **Linux/macOS** (Go 1.21+; o próprio Go baixa a versão pedida no `go.mod`):
  ```bash
  cp .env.example .env   # preencha as chaves
  go run ./cmd/server
  ```

**2. Abrir `http://localhost:8080`**: o frontend vem embutido no binário. Nas abas:
1. **WhatsApp:** conecte o número escaneando o QR Code.
2. **Grupos:** marque os grupos de vagas que devem ser monitorados.
3. **Match Currículo → Currículo salvo:** envie o PDF do currículo com seu e-mail e telefone e deixe ativo. A partir daí o match roda sozinho a cada lote de vagas novas.
4. **Contas de e-mail** (opcional, mas recomendado): clique em **Conectar com Google** ou **Conectar com Microsoft** e autorize o envio de candidaturas. O responsável pela instalação deve configurar o aplicativo OAuth uma vez (veja abaixo). Sem uma conta conectada, as vagas que pedem currículo por e-mail não são disparadas, e costumam ser a maioria.

Pronto: as candidaturas saem sozinhas. Acompanhe em **Match Currículo → Histórico de matches** ou no `log_<timestamp>.txt`.

### Porta

A porta vem da variável `PORT` do `.env` (padrão `8080`). API, frontend e Swagger usam a mesma porta. Uma `PORT` definida no ambiente tem prioridade sobre o `.env`:
```bash
PORT=9090 go run ./cmd/server
```
Os exemplos com `curl` mais abaixo usam `8080`; troque se mudar a porta.

## Como funciona

1. Um watcher escuta os grupos de WhatsApp monitorados e acumula as mensagens em memória.
2. Após 10 minutos de silêncio no grupo, o lote inteiro é processado: cada mensagem vira uma vaga, com embedding gerado localmente pelo Ollama. Vaga postada como imagem entra pela legenda e pelo texto do print, transcrito por OCR no Gemini.
3. Terminado o flush com vagas novas, o match roda sozinho: para cada currículo salvo em `POST /api/v1/candidates`, o currículo é vetorizado e comparado por similaridade de cosseno contra as vagas do dia. O `POST /api/v1/match` continua existindo para uma rodada avulsa.
4. Vagas às quais o candidato já se candidatou são descartadas antes da LLM.
5. As vagas restantes que passam do threshold vão para uma LLM (Gemini ou DeepSeek), que confirma os matches e extrai o canal de contato.
6. Para cada match confirmado, a candidatura é disparada com o currículo em anexo, e a vaga entra no histórico de candidaturas.

As vagas são descartadas no primeiro flush de cada novo dia. O histórico de candidaturas **não**: como o ID da vaga é o sha256 do texto, guardá-lo para sempre é o que impede uma vaga repostada amanhã de gerar uma segunda candidatura. A tabela não é podada (ordem de centenas de linhas por dia).

## Arquitetura

- **`cmd/server/`**: Ponto de entrada. Configura o servidor HTTP com timeouts e desligamento gracioso.
- **`internal/config/`**: Configuração por variáveis de ambiente, com carregamento de `.env` sem dependências externas.
- **`internal/domain/`**: Entidades e contratos — `Vacancy`, `Match`, `Orchestrator`, `VectorStore`, `GroupWatchRepository`.
- **`internal/service/`**: Regra de negócio — o `orchestrator` (indexação e match) e o `GroupWatcher` (buffer e debounce das mensagens de grupo).
- **`internal/handler/`**: Controladores HTTP, middlewares de logging, recuperação de pânico e CORS.
- **`internal/infra/`**: Implementações concretas — SQLite (credenciais, perfis de candidato, grupos, mensagens e vagas), whatsmeow (sessão do WhatsApp), Gemini/DeepSeek (LLM), Ollama (embeddings), OAuth2 (Gmail e Microsoft Graph) e extração de texto de PDF. O OCR das vagas em imagem reusa o cliente do Gemini, sem dependência nova.

### Armazenamento

Tudo vive em SQLite, em dois arquivos: `./db/api.db` (credenciais, currículos salvos e histórico de candidaturas, grupos monitorados, arquivo de mensagens e vagas com seus embeddings) e `./db/whatsapp.db` (sessão do whatsmeow).

Os embeddings ficam como `BLOB` e a busca por similaridade é força bruta em Go — varredura linear com cosseno sobre todas as vagas. Para a escala do projeto (centenas de vagas, limpas diariamente) isso custa milissegundos, e dispensa um banco vetorial dedicado.

## Como Testar a API

### Executando Testes Unitários
Para rodar os testes da aplicação:
```bash
go test -v ./...
```

### Endpoints Disponíveis

A API expõe os seguintes endpoints sob `/api/v1`:

**Vagas e match:**

| Método | Rota | Descrição |
|---|---|---|
| POST | `/api/v1/vacancies/clear` | Limpa a tabela de vagas |
| GET | `/api/v1/vacancies` | Lista todas as vagas atualmente armazenadas |
| DELETE | `/api/v1/vacancies/{id}` | Remove uma vaga específica pelo seu ID |
| POST | `/api/v1/match` | Faz o match de um currículo contra as vagas cadastradas |
| GET | `/api/v1/matches` | Lista o histórico de execuções de match (em memória) |
| GET | `/api/v1/matches/{id}` | Consulta um item do histórico de matches |
| DELETE | `/api/v1/matches/{id}` | Remove um item do histórico de matches |
| GET | `/api/v1/match-prompt` | Lê o `MatchPrompt.MD` (prompt de matching), o texto padrão e as variáveis |
| PUT | `/api/v1/match-prompt` | Grava o `MatchPrompt.MD`; vale a partir do próximo match |

**Currículo salvo (match automático):**

| Método | Rota | Descrição |
|---|---|---|
| POST | `/api/v1/candidates` | Salva o currículo do candidato e liga o match automático |
| GET | `/api/v1/candidates` | Lista os candidatos com currículo salvo (sem o PDF) |
| DELETE | `/api/v1/candidates/{id}` | Remove o currículo salvo, desligando o match automático |

**Credenciais de e-mail:**

| Método | Rota | Descrição |
|---|---|---|
| POST | `/api/v1/credentials` | Registra credenciais OAuth2 (Google/Microsoft) de um candidato para envio de e-mail |
| GET | `/api/v1/oauth/{provider}/start` | Inicia a conexão com `google` ou `microsoft` por redirecionamento |
| GET | `/api/v1/oauth/{provider}/callback` | Recebe a autorização, salva a conta e retorna ao painel |
| GET | `/api/v1/credentials` | Lista os candidatos com credenciais cadastradas (sem expor os segredos) |
| GET | `/api/v1/credentials/{email}` | Consulta as credenciais de um candidato (sem expor os segredos) |
| DELETE | `/api/v1/credentials/{email}` | Remove as credenciais de um candidato |

**Sessão do WhatsApp:**

| Método | Rota | Descrição |
|---|---|---|
| GET | `/api/v1/whatsapp/qr?phone=...` | Gera o QR Code para autenticação do WhatsApp (PNG) |
| GET | `/api/v1/whatsapp/status?phone=...` | Consulta o status da sessão do WhatsApp |
| GET | `/api/v1/whatsapp/connections` | Lista todo número que já completou o pareamento |
| POST | `/api/v1/whatsapp/disconnect?phone=...` | Desconecta a sessão do WhatsApp |

**Monitoramento de grupos:**

| Método | Rota | Descrição |
|---|---|---|
| GET | `/api/v1/whatsapp/groups?phone=...` | Lista os grupos de que o número é membro |
| GET | `/api/v1/whatsapp/groups/watched?phone=...` | Lista os grupos atualmente monitorados |
| PUT | `/api/v1/whatsapp/groups/watched?phone=...` | Substitui o conjunto de grupos monitorados |
| DELETE | `/api/v1/whatsapp/groups/watched?phone=...` | Para de monitorar todos os grupos do número |
| GET | `/api/v1/whatsapp/groups/watched-phones` | Lista os números com pelo menos um grupo monitorado |
| POST | `/api/v1/whatsapp/groups/flush` | Processa imediatamente o buffer de mensagens pendentes |
| GET | `/api/v1/whatsapp/groups/status` | Contagem de pendências e resultado do último flush |

**Outros:**

| Método | Rota | Descrição |
|---|---|---|
| GET | `/swagger/` | Documentação interativa (Swagger UI) |

### Fluxo Típico

**1. Conferir as vagas já indexadas:**
```bash
curl http://localhost:8080/api/v1/vacancies
```
```json
[
  { "index": 0, "text": "Vaga 1: ..." },
  { "index": 1, "text": "Vaga 2: ..." }
]
```

**2. Rodar o match de um currículo** (PDF em Base64) contra as vagas já indexadas:
```bash
curl -X POST http://localhost:8080/api/v1/match \
  -H "Content-Type: application/json" \
  -d '{
    "file_base64": "JVBERi0xLjQK",
    "candidate_email": "candidato@example.com",
    "candidate_phone": "5511999999999"
  }'
```
Retorno esperado (JSON):
```json
{
  "matches": [
    {
      "index": 0,
      "vacancy_id": "vac_3f2a...",
      "reason": "Candidato tem experiência em Go e Clean Architecture",
      "contact_type": "email",
      "contact_target": "rh@empresa.com",
      "status": "Enfileirado"
    }
  ],
  "duration_ms": 4210,
  "status": "success"
}
```

> **A resposta não confirma envio.** Os disparos vão para uma fila espaçada em 20 a 40 segundos por canal, para não parecer robô — uma rodada com muitos matches leva minutos. O `status` de cada match nasce `"Enfileirado"` e vira `"Sucesso (enviado)"` ou uma mensagem de erro conforme a fila drena. Para acompanhar:
>
> ```bash
> curl http://localhost:8080/api/v1/matches          # pega o id da execução
> curl http://localhost:8080/api/v1/matches/<id>     # status atualizado
> ```
>
> A fila vive em memória: um restart do servidor descarta os envios pendentes.
>
> O arquivo de execução (`log_<timestamp>.txt`, gravado no diretório de onde o binário roda) é o registro que sobrevive: cada match entra como `Enfileirado` e ganha um bloco `ENVIO CONCLUÍDO` com o desfecho quando a fila drena.

> **Para candidatura por e-mail funcionar, o candidato precisa conectar a conta** na aba **Contas de e-mail** (veja a seção abaixo), e o `candidate_email` da requisição precisa bater com o e-mail conectado. Sem isso, todo match cujo contato é e-mail aparece como `Não disparado` — e como boa parte das vagas pede currículo por e-mail, isso costuma ser a maioria deles.

### Match Automático

Para não precisar reenviar o currículo a cada lote de vagas, salve-o uma vez:

```bash
curl -X POST http://localhost:8080/api/v1/candidates \
  -H "Content-Type: application/json" \
  -d '{
    "file_base64": "JVBERi0xLjQK",
    "email": "candidato@example.com",
    "phone": "5511999999999",
    "active": true
  }'
```

A partir daí, todo flush que indexa pelo menos uma vaga nova dispara o match em background
para cada perfil `active`, com o mesmo fluxo do `POST /api/v1/match` — inclusive a fila
espaçada de disparos. O acompanhamento continua sendo `GET /api/v1/matches` e o
`log_<timestamp>.txt`.

O `id` do candidato é o e-mail, ou o telefone quando não há e-mail; é ele que indexa o
histórico de candidaturas. Remover o perfil desliga o automático mas **preserva** esse
histórico, então recadastrar o currículo não reabre as vagas já disparadas.

> **Ao ligar isso pela primeira vez**, as vagas já indexadas do dia entram todas na
> primeira rodada. Se não for o que você quer, rode `POST /api/v1/vacancies/clear` antes.

### Prompt de Matching (`MatchPrompt.MD`)

O texto que a IA recebe para decidir quais vagas combinam com o currículo fica no arquivo
`MatchPrompt.MD`, na pasta de onde a API roda (ao lado do `.env` e do `api.exe`). Ele é
criado com o texto padrão na primeira execução e **relido a cada match**, então dá para
editar no bloco de notas ou na aba **Prompt de Match** do painel sem reiniciar.

- `{curriculo}` vira o texto do currículo (no Gemini, que recebe o PDF anexado, vira
  "(currículo em anexo)") e `{vagas}` a lista numerada de vagas. Se faltar alguma, ela é
  acrescentada no fim.
- Comentários `<!-- ... -->` não são enviados à IA.
- O formato da resposta (JSON, índice, cargo, canal e contato de candidatura) é sempre
  acrescentado pelo sistema depois do texto do arquivo: o disparo depende dele e ele não é
  editável.
- Arquivo apagado ou vazio volta ao padrão, embutido no binário
  ([internal/prompt/MatchPrompt.default.md](internal/prompt/MatchPrompt.default.md)).
- O arquivo está no `.gitignore`: é configuração de cada instalação, como o `.env`.

### Credenciais de E-mail (OAuth2) e WhatsApp

No painel, abra **Contas de e-mail**, escolha **Conectar com Google** ou **Conectar com Microsoft** e autorize o acesso na tela do provedor. Ao concluir, você retorna à mesma aba com a conta cadastrada. O e-mail é identificado pela conta autorizada; o candidato não precisa informar Client ID, Client Secret ou Refresh Token.

**Configuração da instalação (uma vez por provedor):**

1. Defina `OAUTH_BASE_URL` no `.env` com a origem do painel/API, por exemplo `http://localhost:8080`. Sem essa variável, o padrão é `http://localhost:<PORT>`. Em produção, use HTTPS e a origem pública, sem caminho.
2. Para Google, crie um cliente OAuth do tipo **Aplicativo da Web**, configure a tela de consentimento e habilite a **Gmail API**. Cadastre exatamente `http://localhost:8080/api/v1/oauth/google/callback` como URI de redirecionamento (substitua a origem pela de `OAUTH_BASE_URL`). Preencha `GOOGLE_CLIENT_ID` e `GOOGLE_CLIENT_SECRET` no `.env`. Em modo de teste, adicione os candidatos como usuários de teste. O fluxo solicita identificação do e-mail e `gmail.send`.
3. Para Microsoft, registre um aplicativo que aceite os tipos de conta desejados (para Outlook pessoal e Microsoft 365, contas organizacionais e pessoais). Adicione uma plataforma **Web** com o redirect URI `http://localhost:8080/api/v1/oauth/microsoft/callback`, ajustando a origem. Configure permissões delegadas **User.Read** e **Mail.Send** do Microsoft Graph. Preencha `MICROSOFT_CLIENT_ID` e `MICROSOFT_CLIENT_SECRET` com o ID do aplicativo e o **valor** do segredo. O fluxo também solicita `offline_access`; algumas organizações exigem consentimento do administrador.
4. Reinicie o servidor após alterar a configuração. É possível configurar apenas um provedor; tentar conectar um provedor não configurado exibe uma mensagem no painel.

Os callbacks usam a origem configurada, inclusive quando o painel é aberto como arquivo local ou com outra API base: o retorno abre o painel servido pela API. A tentativa de conexão expira após 10 minutos e precisa ser reiniciada se o servidor reiniciar. A autorização usa `state` de uso único, cookie HttpOnly e PKCE; a troca do código e o armazenamento do refresh token ocorrem no backend. Tokens e segredos não são enviados ao frontend.

Referências de configuração: [Google OAuth para aplicações Web](https://developers.google.com/identity/protocols/oauth2/web-server) e [Microsoft authorization code flow](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow).

O endpoint manual continua disponível para integrações existentes:
```bash
curl -X POST http://localhost:8080/api/v1/credentials \
  -H "Content-Type: application/json" \
  -d '{
    "email": "candidato@example.com",
    "provider": "google",
    "refresh_token": "...",
    "client_id": "...",
    "client_secret": "..."
  }'
```
As credenciais ficam armazenadas em `./db/api.db` (SQLite) e são usadas pelo `internal/infra/email/oauth.go` para renovar o access token na hora do envio.

Para WhatsApp, autentique um número escaneando o QR Code retornado por `GET /api/v1/whatsapp/qr?phone=<numero>` (sessão gerenciada via `whatsmeow`, persistida em `./db/whatsapp.db`).

---

## Integrações de Disparo

O orquenstrador (`internal/service/orchestrator.go`) usa essas integrações para notificar candidatos automaticamente quando um match é confirmado pela LLM:

### 1. Envio de E-mail (OAuth2)
Implementado em [`internal/infra/email/oauth.go`](internal/infra/email/oauth.go) seguindo o contrato `EmailService` ([`internal/domain/email.go`](internal/domain/email.go)).
Autentica via OAuth2 (Google ou Microsoft) usando o refresh token do candidato, armazenado no SQLite após a conexão pelo painel ou através de `POST /api/v1/credentials`.

### 2. Envio de WhatsApp (whatsmeow)
Implementado em [`internal/infra/whatsapp/whatsmeow.go`](internal/infra/whatsapp/whatsmeow.go) seguindo o contrato `WhatsAppService` ([`internal/domain/whatsapp.go`](internal/domain/whatsapp.go)).
Usa a biblioteca [whatsmeow](https://github.com/tulir/whatsmeow) para manter uma sessão real do WhatsApp Web por número, persistida em `./db/whatsapp.db`.

---

## Frontend

O diretório [`frontend/`](frontend/) contém um cliente web estático — `index.html`, `styles.css` e `app.js`, sem framework, sem build step e sem dependências. É embutido no binário do Go via `//go:embed` ([`frontend/embed.go`](frontend/embed.go)) e servido na raiz (`GET /`) pelo próprio servidor. O CORS liberado (`internal/handler/handler.go`) continua lá para quem preferir servir o front de outra origem.

Cobre os fluxos principais em abas: Vagas (limpar, listar, remover), Match de currículo (upload de PDF avulso e currículo salvo para o match automático), Contas de e-mail (conexão com Google/Microsoft), WhatsApp (QR code, status, desconexão) e Grupos monitorados (seleção, flush manual, status do buffer).

### Rodando
Suba o servidor e acesse `http://localhost:8080` (ou `http://<ip-da-maquina>:8080` de outro dispositivo na rede local). Alterações nos arquivos de `frontend/` só aparecem após recompilar o binário.

O endereço da API é configurável **na própria página**, no campo no topo — não há variável de build. O valor fica salvo no `localStorage` do navegador; o default é a própria origem da página (ou `http://localhost:8080` se aberta via `file://`).

---

## Catálogo de métodos

Todas as funções e métodos do código Go (fora os testes) e do frontend, agrupados por arquivo. Os que começam com letra minúscula são internos ao pacote. Para os endpoints HTTP, veja [Endpoints Disponíveis](#endpoints-disponíveis).

### Contratos (`internal/domain/`)

| Interface | Métodos |
|---|---|
| `Orchestrator` ([orchestrator.go](internal/domain/orchestrator.go)) | `ClearVacancies`, `PopulateVacancyTexts`, `ListVacancies`, `DeleteVacancy`, `MatchResume`, `MatchStoredProfiles`, `ListMatches`, `GetMatch`, `DeleteMatch` |
| `VectorStore` ([vector_store.go](internal/domain/vector_store.go)) | `Clear`, `ExistingVacancyIDs`, `AddVacancies`, `SearchSimilarity`, `ListVacancies`, `DeleteVacancy` |
| `GeminiService` ([gemini.go](internal/domain/gemini.go)), contrato de LLM/embeddings | `MatchResume`, `GetEmbeddings`, `ExtractText` |
| `CandidateRepository` ([candidate.go](internal/domain/candidate.go)) | `SaveProfile`, `ListProfiles`, `DeleteProfile`, `AppliedVacancyIDs`, `MarkApplied` |
| `CredentialsRepository` ([credentials.go](internal/domain/credentials.go)) | `SaveEmailCredentials`, `GetEmailCredentials`, `DeleteEmailCredentials`, `ListEmailCredentials` |
| `GroupWatchRepository` ([group_watch.go](internal/domain/group_watch.go)) | `ListWatchedGroups`, `ListAllWatchedPhones`, `SetWatchedGroups`, `ArchiveMessages` |
| `EmailService` ([email.go](internal/domain/email.go)) | `SendEmail` |
| `WhatsAppService` ([whatsapp.go](internal/domain/whatsapp.go)) | `SendMessage` |
| `WhatsAppManager` ([whatsapp.go](internal/domain/whatsapp.go)) | `SendMessage`, `SendDocument` |

Função solta: `ProfileID(email, phone)` devolve a identidade do candidato, que é o e-mail ou, sem e-mail, o telefone.

### Entrada e configuração

| Função | Descrição |
|---|---|
| `main` ([cmd/server/main.go](cmd/server/main.go)) | Monta as dependências, registra as rotas e serve até o sinal de shutdown |
| `config.Load` | Lê o `.env` e monta a `Config` (servidor e OAuth) |
| `config.LoadEnv` | Abre o arquivo `.env` e repassa para `ParseEnv` |
| `config.ParseEnv` | Lê linhas `KEY=VALUE` e define as variáveis ainda não definidas |
| `config.envOrDefault` | Valor da variável ou o default |

### Handlers HTTP (`internal/handler/`)

**`ProcessorHandler`** ([processor.go](internal/handler/processor.go)): `NewProcessorHandler`, `Clear` (limpa vagas), `List` (lista vagas), `DeleteVacancy`, `Match` (match avulso de currículo), `ListMatches`, `GetMatchRecord`, `DeleteMatch`. Auxiliares: `normalizeBase64` (tira o prefixo `data:...;base64,`), `respondWithError`, `respondWithJSON`.

**`CandidateHandler`** ([candidate_handler.go](internal/handler/candidate_handler.go)): `NewCandidateHandler`, `SaveProfile`, `ListProfiles`, `DeleteProfile`.

**`CredentialsHandler`** ([credentials_handler.go](internal/handler/credentials_handler.go)): `NewCredentialsHandler`, `RegisterCredentials`, `ListCredentials`, `GetCredentials`, `DeleteCredentials`, `GetWhatsAppQR`, `GetWhatsAppStatus`, `ListWhatsAppConnections`, `DisconnectWhatsApp`.

**`GroupWatchHandler`** ([group_watch_handler.go](internal/handler/group_watch_handler.go)): `NewGroupWatchHandler`, `ListGroups`, `GetWatchedGroups`, `ListWatchedPhones`, `SetWatchedGroups`, `UnwatchAllGroups`, `FlushNow`, `Status`.

**`OAuthHandler`** ([oauth_handler.go](internal/handler/oauth_handler.go)):

| Método | Descrição |
|---|---|
| `NewOAuthHandler` | Cria o handler com os provedores Google/Microsoft da config |
| `RegisterRoutes` | Registra `/oauth/{provider}/start` e `/callback` |
| `Start` | Gera `state` e PKCE e redireciona para o provedor |
| `Callback` | Troca o código por tokens, confere o escopo e salva a conta |
| `provider` | Devolve o provedor só se estiver configurado |
| `cookie` | Monta o cookie HttpOnly da tentativa de conexão |
| `result` | Redireciona de volta ao painel com o resultado |
| `requestJSON` | Faz uma requisição ao provedor e decodifica o JSON |
| `hasSendScope` | Verifica se o escopo de envio foi concedido |

**`PromptHandler`** ([prompt_handler.go](internal/handler/prompt_handler.go)): `NewPromptHandler`, `RegisterRoutes`, `GetMatchPrompt`, `SaveMatchPrompt`.

**Rotas e middlewares** ([handler.go](internal/handler/handler.go)): `RegisterRoutes` (monta o mux com os middlewares), `corsMiddleware`, `loggingMiddleware`, `recoveryMiddleware`, `newResponseWriter` / `responseWriter.WriteHeader` (captura o status para o log).

### Serviços (`internal/service/`)

**`orchestrator`** ([orchestrator.go](internal/service/orchestrator.go)):

| Método | Descrição |
|---|---|
| `NewOrchestrator` | Cria o orquestrador e sobe o dispatcher |
| `ClearVacancies` / `ListVacancies` / `DeleteVacancy` | Repassam ao banco vetorial |
| `PopulateVacancyTexts` / `populateItems` | Gera embeddings das vagas novas e indexa |
| `MatchResume` | Extrai o currículo, busca vagas similares, confirma com a LLM e enfileira as candidaturas |
| `MatchStoredProfiles` | Roda o match de cada perfil ativo salvo |
| `matchProfile` | Match de um perfil, convertendo pânico em erro |
| `ListMatches` / `GetMatch` / `DeleteMatch` | Histórico de matches em memória |
| `recordMatch` / `snapshot` | Grava no histórico / copia para leitura fora do lock |
| `buildDispatchJob` | Monta o job de envio (e-mail ou WhatsApp) de um match |
| `sendJob` | Executa um job da fila |
| `setMatchStatus` / `matchStatusSetter` | Atualizam o status de um match conforme a fila drena |
| `applicationMessage` / `applicationSubject` | Texto e assunto da candidatura |
| `greeting` / `loadMessageTZ` | Saudação pela hora / fuso de `MESSAGE_TZ` |
| `sanitizeRole` | Cargo em uma linha com até 80 caracteres |
| `embeddingPrefix` | Prefixo de embedding vindo do env |
| `writeExecutionLog` / `appendToLog` / `appendDispatchOutcome` / `summarizeVacancy` | Arquivo `log_<timestamp>.txt` |

**`dispatcher`** ([dispatcher.go](internal/service/dispatcher.go)): `newDispatcher` (um worker por canal), `enqueue` (enfileira sem bloquear), `worker` (drena espaçando os envios), `sendDelay` (20 a 40 s), `stop`.

**`GroupWatcher`** ([group_watcher.go](internal/service/group_watcher.go)):

| Método | Descrição |
|---|---|
| `NewGroupWatcher` | Cria o watcher |
| `Bootstrap` | Reinstala os listeners de todo número monitorado |
| `ListJoinedGroups` / `GetWatchedGroups` / `ListWatchedPhones` | Consultas de grupos |
| `SetWatchedGroups` | Persiste os grupos e reinstala o listener |
| `onMessage` / `resetDebounce` | Acumula a mensagem no buffer e reinicia o debounce |
| `FlushNow` | Processa o buffer, indexa as vagas e arquiva as mensagens |
| `ocrPending` | OCR das imagens do lote |
| `Status` / `recordRun` | Pendências e resultado do último flush |
| `debounceDelayFromEnv` | Lê `GROUP_FLUSH_DEBOUNCE` |
| `sameDay` | Compara datas (limpeza diária das vagas) |

### Infraestrutura (`internal/infra/`)

**SQLite** ([db/](internal/infra/db/)):

| Arquivo | Funções / métodos |
|---|---|
| [sqlite.go](internal/infra/db/sqlite.go) | `Open`, `NewSQLRepo`, `SaveEmailCredentials`, `GetEmailCredentials`, `DeleteEmailCredentials`, `ListEmailCredentials` |
| [candidate.go](internal/infra/db/candidate.go) | `NewCandidateRepo`, `SaveProfile`, `ListProfiles`, `DeleteProfile`, `AppliedVacancyIDs`, `MarkApplied` |
| [group_watch.go](internal/infra/db/group_watch.go) | `NewGroupWatchRepo`, `ListWatchedGroups`, `ListAllWatchedPhones`, `SetWatchedGroups`, `ArchiveMessages` |
| [vacancy.go](internal/infra/db/vacancy.go) | `NewVacancyStore`, `Clear`, `ExistingVacancyIDs`, `AddVacancies`, `SearchSimilarity`, `ListVacancies`, `DeleteVacancy`; auxiliares `vacancyID` (sha256 do texto), `encodeEmbedding`, `decodeEmbedding`, `cosineSimilarity` |

**LLM e embeddings** (todos implementam `GeminiService`: `MatchResume`, `GetEmbeddings`, `ExtractText`):

| Arquivo | Construtor | Extras |
|---|---|---|
| [gemini/client.go](internal/infra/gemini/client.go) | `NewGeminiClient` | `ocrImage` (OCR multimodal) |
| [deepseek/client.go](internal/infra/deepseek/client.go) | `NewDeepSeekClient` | `chat` (chat completions), `ocrImage` |
| [ollama/client.go](internal/infra/ollama/client.go) | `NewOllamaClient` | Só embeddings |
| [multillm/fallback.go](internal/infra/multillm/fallback.go) | `NewFallbackLLMService` | Tenta o primário e cai no secundário |

**E-mail** ([email/oauth.go](internal/infra/email/oauth.go)): `NewOAuthEmailService`, `SendEmail`, `refreshGoogleToken`, `refreshMicrosoftToken`, `sendGoogleEmail`, `sendMicrosoftEmail`, `buildRawRFC822` (mensagem com anexo para o Gmail), `writeWrapped` (base64 em linhas de 76).

**PDF** ([pdf/extractor.go](internal/infra/pdf/extractor.go)): `ExtractTextFromBase64` (texto de PDF ou texto puro), `PageImages` (imagens das páginas, para OCR de PDF sem texto), `decodeImageXObject`.

**WhatsApp** ([whatsapp/whatsmeow.go](internal/infra/whatsapp/whatsmeow.go)):

| Método | Descrição |
|---|---|
| `NewWhatsMeowManager` | Abre o store `whatsapp.db` |
| `EnsureClient` / `ensureClient` | Devolve o client do número, criando um device para parear |
| `GetQR` | QR Code de pareamento em PNG |
| `GetStatus` / `ListConnected` | Status de um número / de todos os pareados |
| `ListJoinedGroups` | Grupos de que o número é membro |
| `WatchGroups` | Instala o handler de mensagens dos grupos monitorados |
| `Disconnect` | Desloga e apaga a sessão |
| `SendMessage` / `SendDocument` | Envia texto / documento com legenda |
| `extractText` | Texto de uma mensagem (incluindo legendas) |
| `buildRecipientJID` / `resolveRecipient` | Monta o JID do destino e resolve o nono dígito |
| `sendTypingIndicator` / `typingDuration` | "Digitando..." por 3 a 7 s antes do envio |

### Frontend ([frontend/app.js](frontend/app.js))

| Função | Descrição |
|---|---|
| `apiBase` | URL base da API digitada no topo da página |
| `api` | `fetch` com JSON e tratamento de erro |
| `checkHealth` | Indicador de conexão com a API |
| `handle` | Mostra "Carregando..." e exibe o erro, se houver |
| `renderMsg` / `renderJson` / `escapeHtml` | Renderização segura de mensagens e JSON |
| `fileToBase64` | Lê o arquivo enviado como Base64 |
| `loadVacancies` / `loadCandidates` / `loadMatches` / `loadCredentials` / `loadWappConnections` | Carregam cada aba |
| `groupsPhone` / `renderGroups` / `saveWatchedGroups` | Seleção e gravação dos grupos monitorados |
