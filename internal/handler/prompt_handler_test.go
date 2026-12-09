package handler

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"api/internal/prompt"
)

func promptMux(t *testing.T) (*http.ServeMux, string) {
	t.Helper()
	old := prompt.MatchFile
	prompt.MatchFile = filepath.Join(t.TempDir(), "MatchPrompt.MD")
	t.Cleanup(func() { prompt.MatchFile = old })

	mux := http.NewServeMux()
	NewPromptHandler().RegisterRoutes(mux)
	return mux, prompt.MatchFile
}

func doPrompt(t *testing.T, mux *http.ServeMux, method, body string) (*httptest.ResponseRecorder, matchPromptResponse) {
	t.Helper()
	req := httptest.NewRequest(method, "/api/v1/match-prompt", strings.NewReader(body))
	rec := httptest.NewRecorder()
	mux.ServeHTTP(rec, req)
	var resp matchPromptResponse
	if rec.Code == http.StatusOK {
		if err := json.Unmarshal(rec.Body.Bytes(), &resp); err != nil {
			t.Fatalf("resposta não é JSON: %v", err)
		}
	}
	return rec, resp
}

func TestGetMatchPrompt_ReadsFile(t *testing.T) {
	mux, path := promptMux(t)

	_, resp := doPrompt(t, mux, http.MethodGet, "")
	if resp.Content != prompt.DefaultMatch || resp.Default != prompt.DefaultMatch {
		t.Error("sem arquivo, o GET deveria devolver o padrão")
	}

	if err := os.WriteFile(path, []byte("editado no bloco de notas {vagas}"), 0o644); err != nil {
		t.Fatal(err)
	}
	_, resp = doPrompt(t, mux, http.MethodGet, "")
	if resp.Content != "editado no bloco de notas {vagas}" {
		t.Errorf("Content = %q", resp.Content)
	}
	if len(resp.Variables) == 0 || resp.MaxLength == 0 {
		t.Errorf("faltam variables/max_length: %+v", resp)
	}
}

func TestSaveMatchPrompt(t *testing.T) {
	mux, path := promptMux(t)

	rec, resp := doPrompt(t, mux, http.MethodPut, `{"content":"Só remoto. {curriculo} {vagas}"}`)
	if rec.Code != http.StatusOK {
		t.Fatalf("status %d: %s", rec.Code, rec.Body)
	}
	if resp.Content != "Só remoto. {curriculo} {vagas}" {
		t.Errorf("Content = %q", resp.Content)
	}
	if b, _ := os.ReadFile(path); string(b) != "Só remoto. {curriculo} {vagas}" {
		t.Errorf("arquivo = %q", b)
	}

	rec, _ = doPrompt(t, mux, http.MethodPut, `{"content":"{curiculo}"}`)
	if rec.Code != http.StatusBadRequest {
		t.Errorf("variável desconhecida: status %d, quer 400", rec.Code)
	}

	rec, _ = doPrompt(t, mux, http.MethodPut, `{`)
	if rec.Code != http.StatusBadRequest {
		t.Errorf("JSON inválido: status %d, quer 400", rec.Code)
	}

	if b, _ := os.ReadFile(path); string(b) != "Só remoto. {curriculo} {vagas}" {
		t.Errorf("PUT recusado alterou o arquivo: %q", b)
	}
}
