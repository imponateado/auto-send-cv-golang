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
4. **Credenciais Email** (opcional, mas recomendado): cadastre o OAuth2 do Gmail/Outlook. Sem isso, as vagas que pedem currículo por e-mail não são disparadas, e costumam ser a maioria.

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

> **Para candidatura por e-mail funcionar, o candidato precisa ter credenciais OAuth2 cadastradas** via `POST /api/v1/credentials` (veja a seção abaixo), e o `candidate_email` da requisição precisa bater com o e-mail cadastrado. Sem isso, todo match cujo contato é e-mail aparece como `Não disparado` — e como boa parte das vagas pede currículo por e-mail, isso costuma ser a maioria deles.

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

### Credenciais de E-mail (OAuth2) e WhatsApp

Antes de disparar e-mails automáticos em nome do candidato, registre as credenciais OAuth2 (`google` ou `microsoft`) obtidas via consentimento do usuário:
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
Autentica via OAuth2 (Google ou Microsoft) usando o refresh token do candidato, armazenado no SQLite através de `POST /api/v1/credentials`.

### 2. Envio de WhatsApp (whatsmeow)
Implementado em [`internal/infra/whatsapp/whatsmeow.go`](internal/infra/whatsapp/whatsmeow.go) seguindo o contrato `WhatsAppService` ([`internal/domain/whatsapp.go`](internal/domain/whatsapp.go)).
Usa a biblioteca [whatsmeow](https://github.com/tulir/whatsmeow) para manter uma sessão real do WhatsApp Web por número, persistida em `./db/whatsapp.db`.

---

## Frontend

O diretório [`frontend/`](frontend/) contém um cliente web estático — `index.html`, `styles.css` e `app.js`, sem framework, sem build step e sem dependências. É embutido no binário do Go via `//go:embed` ([`frontend/embed.go`](frontend/embed.go)) e servido na raiz (`GET /`) pelo próprio servidor. O CORS liberado (`internal/handler/handler.go`) continua lá para quem preferir servir o front de outra origem.

Cobre os fluxos principais em abas: Vagas (limpar, listar, remover), Match de currículo (upload de PDF avulso e currículo salvo para o match automático), Credenciais de e-mail (OAuth2), WhatsApp (QR code, status, desconexão) e Grupos monitorados (seleção, flush manual, status do buffer).

### Rodando
Suba o servidor e acesse `http://localhost:8080` (ou `http://<ip-da-maquina>:8080` de outro dispositivo na rede local). Alterações nos arquivos de `frontend/` só aparecem após recompilar o binário.

O endereço da API é configurável **na própria página**, no campo no topo — não há variável de build. O valor fica salvo no `localStorage` do navegador; o default é a própria origem da página (ou `http://localhost:8080` se aberta via `file://`).
