package deepseek

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net/http"
	"strings"
	"time"

	"api/internal/domain"
	"api/internal/infra/pdf"
)

type deepseekClient struct {
	apiKey     string
	model      string
	apiURL     string
	httpClient *http.Client
}

// NewDeepSeekClient returns a domain.GeminiService backed by a *deepseekClient
// using the native HTTP client.
func NewDeepSeekClient(apiKey, model string) domain.GeminiService {
	if model == "" {
		model = "deepseek-flash"
	}
	return &deepseekClient{
		apiKey: apiKey,
		model:  model,
		apiURL: "https://api.deepseek.com",
		httpClient: &http.Client{
			Timeout: 5 * time.Minute,
		},
	}
}

type deepseekRequest struct {
	Model          string          `json:"model"`
	Messages       []chatMessage   `json:"messages"`
	ResponseFormat *responseFormat `json:"response_format,omitempty"`
}

// chatMessage.Content é string para texto puro ou []contentPart quando a
// mensagem leva imagem, como a API compatível com OpenAI aceita.
type chatMessage struct {
	Role    string `json:"role"`
	Content any    `json:"content"`
}

type contentPart struct {
	Type     string    `json:"type"`
	Text     string    `json:"text,omitempty"`
	ImageURL *imageURL `json:"image_url,omitempty"`
}

type imageURL struct {
	URL    string `json:"url"`
	Detail string `json:"detail,omitempty"`
}

type responseFormat struct {
	Type string `json:"type"`
}

type deepseekResponse struct {
	Choices []choice `json:"choices"`
}

type choice struct {
	Message struct {
		Content string `json:"content"`
	} `json:"message"`
}

func (c *deepseekClient) MatchResume(ctx context.Context, fileB64 string, fileMime string, vacancies []string) (*domain.MatchResult, error) {
	if c.apiKey == "" {
		return nil, fmt.Errorf("deepseek client is misconfigured: api key is required")
	}

	// ExtractText e não o parser direto: currículo em PDF só com imagem precisa
	// do OCR, senão o prompt vai sem currículo e a resposta é sempre zero matches.
	resumeText, err := c.ExtractText(ctx, fileB64, fileMime)
	if err != nil {
		return nil, fmt.Errorf("failed to extract text from resume: %w", err)
	}
	if strings.TrimSpace(resumeText) == "" {
		return nil, fmt.Errorf("currículo sem texto legível")
	}

	var builder strings.Builder
	builder.WriteString("Abaixo está o texto extraído do currículo de um candidato e uma lista de vagas de emprego.\n")
	builder.WriteString("Analise o currículo e compare-o com cada uma das vagas.\n")
	builder.WriteString("Retorne no formato JSON estruturado quais vagas dão match com o candidato.\n")
	builder.WriteString("Para cada match, identifique: o index da vaga na lista, o cargo, o motivo, o canal de contato ('email' ou 'whatsapp') e o email ou telefone de destino indicado no texto da vaga.\n")
	builder.WriteString("O campo 'role' é o cargo copiado do anúncio, sem inventar nem reescrever, porque vai literalmente na mensagem enviada ao recrutador. Se o anúncio não disser o cargo, retorne string vazia.\n")
	builder.WriteString("Se o canal de contato for 'whatsapp', o contact_target deve conter APENAS dígitos, incluindo o código do país do Brasil (55) antes do DDD, sem parênteses, espaços ou hífens (ex: \"(61) 99205-5310\" vira \"5561992055310\").\n\n")
	builder.WriteString("A resposta DEVE ser um objeto JSON válido seguindo estritamente este formato:\n")
	builder.WriteString("{\n  \"matches\": [\n    {\n      \"index\": 0,\n      \"role\": \"cargo copiado do anúncio\",\n      \"reason\": \"motivo detalhado em português\",\n      \"contact_type\": \"email\" ou \"whatsapp\",\n      \"contact_target\": \"email ou telefone (somente dígitos com código do país se whatsapp)\"\n    }\n  ]\n}\n\n")
	builder.WriteString("Currículo do Candidato:\n")
	builder.WriteString(resumeText)
	builder.WriteString("\n\nLista de Vagas:\n")
	for i, v := range vacancies {
		builder.WriteString(fmt.Sprintf("%d: %s\n", i, v))
	}

	messages := []chatMessage{
		{
			Role:    "system",
			Content: "Você é um assistente de recrutamento e seleção especialista em compatibilidade de currículos com vagas de emprego. Você responde apenas com o JSON estruturado solicitado.",
		},
		{
			Role:    "user",
			Content: builder.String(),
		},
	}

	log.Printf("[DeepSeekClient] Marshalling request payload for MatchResume with %d vacancies...", len(vacancies))
	responseText, err := c.chat(ctx, messages, true)
	if err != nil {
		return nil, err
	}
	log.Printf("[DeepSeekClient] Raw response content from model:\n%s", responseText)

	var matchResult domain.MatchResult
	if err := json.Unmarshal([]byte(responseText), &matchResult); err != nil {
		log.Printf("[DeepSeekClient] Error unmarshalling structured JSON: %v", err)
		return nil, fmt.Errorf("failed to parse structured result from deepseek response text: %w. Response was: %s", err, responseText)
	}

	log.Printf("[DeepSeekClient] Successfully parsed %d matches from JSON", len(matchResult.Matches))
	return &matchResult, nil
}

// chat manda messages ao endpoint de chat completions e devolve o conteúdo da
// primeira resposta. jsonMode pede objeto JSON na resposta.
func (c *deepseekClient) chat(ctx context.Context, messages []chatMessage, jsonMode bool) (string, error) {
	reqPayload := deepseekRequest{Model: c.model, Messages: messages}
	if jsonMode {
		reqPayload.ResponseFormat = &responseFormat{Type: "json_object"}
	}

	jsonBytes, err := json.Marshal(reqPayload)
	if err != nil {
		return "", fmt.Errorf("failed to marshal deepseek request: %w", err)
	}

	url := fmt.Sprintf("%s/chat/completions", c.apiURL)
	req, err := http.NewRequestWithContext(ctx, "POST", url, bytes.NewBuffer(jsonBytes))
	if err != nil {
		return "", fmt.Errorf("failed to create http request to deepseek: %w", err)
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", fmt.Sprintf("Bearer %s", c.apiKey))

	log.Printf("[DeepSeekClient] Sending POST request to %s (model: %s, payload size: %d bytes)...", url, c.model, len(jsonBytes))
	startHttp := time.Now()
	resp, err := c.httpClient.Do(req)
	if err != nil {
		log.Printf("[DeepSeekClient] HTTP request failed after %s: %v", time.Since(startHttp), err)
		return "", fmt.Errorf("http request to deepseek failed: %w", err)
	}
	defer resp.Body.Close()

	latency := time.Since(startHttp)
	log.Printf("[DeepSeekClient] HTTP response received in %s. Status code: %d", latency, resp.StatusCode)

	if resp.StatusCode != http.StatusOK {
		respBytes, _ := io.ReadAll(resp.Body)
		log.Printf("[DeepSeekClient] Error response body: %s", string(respBytes))
		return "", &domain.StatusError{Provider: "deepseek", Code: resp.StatusCode, Body: string(respBytes)}
	}

	var dsRes deepseekResponse
	if err := json.NewDecoder(resp.Body).Decode(&dsRes); err != nil {
		return "", fmt.Errorf("failed to decode deepseek response: %w", err)
	}

	if len(dsRes.Choices) == 0 || dsRes.Choices[0].Message.Content == "" {
		log.Println("[DeepSeekClient] Error: DeepSeek returned an empty candidate list or empty content")
		return "", fmt.Errorf("deepseek returned an empty response")
	}

	return dsRes.Choices[0].Message.Content, nil
}

type deepseekEmbedRequest struct {
	Model string   `json:"model"`
	Input []string `json:"input"`
}

type deepseekEmbedResponse struct {
	Object string              `json:"object"`
	Data   []deepseekEmbedData `json:"data"`
}

type deepseekEmbedData struct {
	Object    string    `json:"object"`
	Index     int       `json:"index"`
	Embedding []float32 `json:"embedding"`
}

func (c *deepseekClient) GetEmbeddings(ctx context.Context, texts []string) ([][]float32, error) {
	return nil, fmt.Errorf("deepseek does not support embeddings (embeddings endpoint is not available on the official DeepSeek API). Please configure Gemini as the embedding provider")
}

// ExtractText extrai texto de um documento. Imagem vai para o OCR com visão do
// DeepSeek; PDF e texto puro ficam no parser local, exceto PDF sem camada de
// texto, cujas imagens vão para o OCR (a API não aceita PDF).
func (c *deepseekClient) ExtractText(ctx context.Context, fileB64 string, fileMime string) (string, error) {
	if strings.HasPrefix(fileMime, "image/") {
		return c.ocrImage(ctx, fileB64, fileMime, ocrPrompt)
	}
	text, err := pdf.ExtractTextFromBase64(fileB64, fileMime)
	if err != nil || strings.TrimSpace(text) != "" || !strings.Contains(fileMime, "pdf") {
		return text, err
	}

	log.Println("[DeepSeekClient] PDF sem texto extraível, recorrendo ao OCR das imagens...")
	images, err := pdf.PageImages(fileB64)
	if err != nil {
		return "", fmt.Errorf("PDF sem texto e sem imagem legível: %w", err)
	}
	var pages []string
	for _, img := range images {
		t, err := c.ocrImage(ctx, img.B64, img.Mime, resumeOCRPrompt)
		if err != nil {
			return "", err
		}
		pages = append(pages, t)
	}
	text = strings.TrimSpace(strings.Join(pages, "\n"))
	if text == "" {
		return "", fmt.Errorf("OCR do PDF não retornou texto")
	}
	return text, nil
}

// Mesmos prompts do OCR do Gemini (ver gemini/client.go): transcrição literal,
// porque o texto lido vira vaga indexada ou base do matching.
const ocrPrompt = `Transcreva TODO o texto visível nesta imagem, que é o anúncio de uma vaga de emprego publicado em um grupo de WhatsApp.
Copie literalmente: cargo, requisitos, local, salário e principalmente o e-mail ou telefone de contato para candidatura.
Não resuma, não interprete e não complete o que não está escrito.
Se a imagem não contiver texto legível, responda com uma string vazia.`

const resumeOCRPrompt = `Transcreva TODO o texto visível neste documento, que é o currículo de um candidato.
Copie literalmente: nome, contato, objetivo, experiências, formação, cursos e habilidades, na ordem em que aparecem.
Não resuma, não interprete e não complete o que não está escrito.
Se o documento não contiver texto legível, responda com uma string vazia.`

// ocrImage manda a imagem ao modelo com visão e devolve o texto transcrito.
func (c *deepseekClient) ocrImage(ctx context.Context, fileB64, fileMime, prompt string) (string, error) {
	if c.apiKey == "" {
		return "", fmt.Errorf("deepseek client is misconfigured: api key is required")
	}
	if idx := strings.Index(fileB64, ","); idx != -1 {
		fileB64 = fileB64[idx+1:]
	}
	fileB64 = strings.Join(strings.Fields(fileB64), "")

	log.Printf("[DeepSeekClient] OCR: enviando %s (%d bytes em base64)...", fileMime, len(fileB64))
	text, err := c.chat(ctx, []chatMessage{{
		Role: "user",
		Content: []contentPart{
			{Type: "text", Text: prompt},
			{Type: "image_url", ImageURL: &imageURL{URL: "data:" + fileMime + ";base64," + fileB64, Detail: "high"}},
		},
	}}, false)
	if err != nil {
		return "", err
	}
	text = strings.TrimSpace(text)
	log.Printf("[DeepSeekClient] OCR: %d caracteres transcritos.", len(text))
	return text, nil
}
