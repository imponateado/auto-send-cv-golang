package handler

import (
	"encoding/json"
	"log"
	"net/http"

	"api/internal/prompt"
)

// PromptHandler expõe o MatchPrompt.MD para a aba de edição do painel. O
// arquivo continua sendo a fonte da verdade: o que for salvo pelo bloco de notas
// aparece aqui no próximo GET.
type PromptHandler struct{}

func NewPromptHandler() *PromptHandler { return &PromptHandler{} }

func (h *PromptHandler) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("GET /api/v1/match-prompt", h.GetMatchPrompt)
	mux.HandleFunc("PUT /api/v1/match-prompt", h.SaveMatchPrompt)
}

type matchPromptResponse struct {
	Content   string   `json:"content"`
	Default   string   `json:"default"`
	Variables []string `json:"variables"`
	File      string   `json:"file"`
	MaxLength int      `json:"max_length"`
}

func matchPromptPayload(content string) matchPromptResponse {
	return matchPromptResponse{
		Content:   content,
		Default:   prompt.DefaultMatch,
		Variables: prompt.MatchVars,
		File:      prompt.MatchFile,
		MaxLength: prompt.MaxMatchPrompt,
	}
}

// GetMatchPrompt devolve o conteúdo atual do MatchPrompt.MD (ou o padrão, se o
// arquivo não existir) junto do texto padrão e das variáveis aceitas.
// @Summary Lê o prompt de matching (MatchPrompt.MD)
// @Tags Prompt
// @Produce json
// @Success 200 {object} matchPromptResponse
// @Failure 500 {object} domain.ErrorResponse "Erro ao ler o arquivo"
// @Router /api/v1/match-prompt [get]
func (h *PromptHandler) GetMatchPrompt(w http.ResponseWriter, r *http.Request) {
	content, err := prompt.ReadMatch()
	if err != nil {
		log.Printf("[PromptHandler] Falha ao ler %s: %v", prompt.MatchFile, err)
		respondWithError(w, http.StatusInternalServerError, "Failed to read "+prompt.MatchFile+": "+err.Error())
		return
	}
	respondWithJSON(w, http.StatusOK, matchPromptPayload(content))
}

type matchPromptRequest struct {
	Content string `json:"content"`
}

// SaveMatchPrompt grava o MatchPrompt.MD. Vale a partir do próximo match, sem
// reiniciar. Conteúdo vazio restaura o padrão.
// @Summary Salva o prompt de matching (MatchPrompt.MD)
// @Tags Prompt
// @Accept json
// @Produce json
// @Param request body matchPromptRequest true "Novo conteúdo do prompt"
// @Success 200 {object} matchPromptResponse
// @Failure 400 {object} domain.ErrorResponse "Prompt inválido"
// @Failure 500 {object} domain.ErrorResponse "Erro ao gravar o arquivo"
// @Router /api/v1/match-prompt [put]
func (h *PromptHandler) SaveMatchPrompt(w http.ResponseWriter, r *http.Request) {
	var req matchPromptRequest
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		respondWithError(w, http.StatusBadRequest, "Invalid JSON payload: "+err.Error())
		return
	}
	if err := prompt.ValidateMatch(req.Content); err != nil {
		respondWithError(w, http.StatusBadRequest, err.Error())
		return
	}
	if err := prompt.SaveMatch(req.Content); err != nil {
		log.Printf("[PromptHandler] Falha ao gravar %s: %v", prompt.MatchFile, err)
		respondWithError(w, http.StatusInternalServerError, "Failed to write "+prompt.MatchFile+": "+err.Error())
		return
	}
	content, err := prompt.ReadMatch()
	if err != nil {
		respondWithError(w, http.StatusInternalServerError, "Failed to read "+prompt.MatchFile+": "+err.Error())
		return
	}
	log.Printf("[PromptHandler] %s atualizado pelo painel (%d caracteres).", prompt.MatchFile, len([]rune(content)))
	respondWithJSON(w, http.StatusOK, matchPromptPayload(content))
}
