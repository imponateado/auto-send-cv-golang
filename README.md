# AutoSendCv: port em .NET da API de match automático de vagas

Port para .NET 10 do `auto-send-cv-golang`. Monitora grupos de WhatsApp, indexa cada mensagem como vaga e compara com o currículo salvo. Quando a LLM confirma o match, dispara a candidatura por e-mail ou WhatsApp. O painel, as rotas, o `.env` e o formato dos bancos são os mesmos da versão em Go.

## Rodar

Precisa de:

- **.NET SDK 10**;
- **Go 1.26+**, só para compilar a ponte do WhatsApp (o `dotnet build` faz isso sozinho);
- [Ollama](https://ollama.com) com `ollama pull nomic-embed-text`;
- uma LLM com API compatível com a da OpenAI (veja [LLM](#llm)).

**Linux/macOS:**

```bash
cp .env.example .env   # preencha as chaves
dotnet run --project src/AutoSendCv
```

**Windows:** dois cliques em `dois cliques aqui.cmd`. Se faltar o .NET SDK ou o Go, ele baixa versões portáteis em `.tools\`.

Abra `http://localhost:8080` (a porta vem de `PORT`). A documentação das rotas fica em `/swagger`.

O `.env`, o `db/`, o `MatchPrompt.MD` e os `log_<timestamp>.txt` ficam no diretório de trabalho: a raiz do repositório com `dotnet run`, ou a pasta de onde você chamar o executável publicado.

### Aproveitar os dados da versão em Go

Pare a versão em Go e copie `.env`, `db/` e `MatchPrompt.MD` para a raiz deste projeto. Credenciais, currículos, histórico de candidaturas e a sessão pareada do WhatsApp continuam valendo.

> **Não rode as duas versões ao mesmo tempo com o mesmo `whatsapp.db`** (nem com uma cópia dele). As duas usariam a mesma sessão, e o WhatsApp derruba uma delas ou invalida o pareamento.

### LLM

Preencha no `.env` `OPENAI_API_HOST`, `OPENAI_API_MODEL` e `OPENAI_API_KEY`. O host é a URL base, até antes de `/chat/completions`; o `.env.example` traz a de vários provedores. O modelo precisa ler imagens, ou então defina um que leia em `OPENAI_API_VISION_MODEL`.

`OPENAI_FALLBACK_API_*` tem os mesmos campos e é opcional. Cada provedor é tentado até 3 vezes em falha de rede ou erro 5xx. Em 429 ou timeout (`OPENAI_API_TIMEOUT_SECONDS`, 120 s), o primeiro passa direto para o fallback.

`GEMINI_*`, `DEEPSEEK_*` e `LLM_PROVIDER` não são mais lidos. Um `.env` antigo precisa ser convertido.

### Contas de e-mail (OAuth)

Cadastre no Google ou na Microsoft um aplicativo **Web** com a URI de redirecionamento `<OAUTH_BASE_URL>/api/v1/oauth/google/callback` (ou `/microsoft/callback`) e preencha no `.env` o par `*_CLIENT_ID` e `*_CLIENT_SECRET`. O Google precisa da Gmail API habilitada. A Microsoft precisa das permissões delegadas **User.Read** e **Mail.Send**.

## Por que ainda há Go no projeto

Não existe biblioteca .NET confiável para o protocolo do WhatsApp Web. O protocolo ficou em `whatsapp-bridge/`, um processo auxiliar pequeno que usa a mesma versão do [whatsmeow](https://github.com/tulir/whatsmeow). Ele não tem regra de negócio: recebe pedidos e devolve eventos em JSON, uma linha por mensagem, por stdin/stdout. Se a ponte cair, o servidor para com código 1 em vez de seguir sem monitorar nada.

## Estrutura

| Pasta | Conteúdo |
|---|---|
| `src/AutoSendCv/Domain` | Entidades e contratos |
| `src/AutoSendCv/Services` | Orquestrador, fila de envio e monitor de grupos |
| `src/AutoSendCv/Handlers` | Rotas HTTP, middlewares e OAuth |
| `src/AutoSendCv/Infra` | SQLite, LLM, Ollama, e-mail, PDF e WhatsApp |
| `src/AutoSendCv/Prompt` | `MatchPrompt.MD` |
| `src/AutoSendCv/frontend` | Painel, embutido na dll |
| `whatsapp-bridge` | Ponte do WhatsApp em Go |
| `tests/AutoSendCv.Tests` | Testes: `dotnet test` |

## Diferenças em relação à versão em Go

| Assunto | Mudança |
|---|---|
| Texto do PDF | O PdfPig separa as linhas; a versão em Go colava uma na outra ("Fulano de TalDesenvolvedor"). O score de similaridade muda um pouco. |
| LLM | Uma API compatível com a da OpenAI, com fallback opcional, no lugar dos clientes do Gemini e do DeepSeek. |
| PDF só com imagem | As imagens das páginas vão para o OCR (JPEG ou PNG); o PDF em si nunca é enviado. |
| E-mail pela Microsoft | O texto é escapado antes de virar HTML. |
| Destinatário de e-mail | Endereço com quebra de linha é recusado, porque ele vem do texto da vaga e poderia injetar cabeçalhos. |
| Primeiro envio pelo WhatsApp | Espera até 4 s pela autenticação, não só pela conexão. |
| Listas vazias | Sempre `[]`; a versão em Go às vezes devolvia `null`. |
| Mensagens de erro | Mesmos códigos HTTP e mesmo formato, mas o detalhe técnico tem outro texto. |
| Swagger | Gerado a partir das rotas, em vez do `docs/docs.go`. |

Não foram portados `WhatsAppManager.SendMessage` e `WhatsAppService`, que não tinham nenhum uso.
