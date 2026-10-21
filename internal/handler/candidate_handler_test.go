package handler

import (
	"context"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"api/internal/domain"
)

// fakeMessageRepo só implementa o que UpdateMessage usa; chamar outro método
// panica pela interface nula embutida.
type fakeMessageRepo struct {
	domain.CandidateRepository
	found bool
	got   string
}

func (f *fakeMessageRepo) UpdateMessage(_ context.Context, _, _, _, template string) (bool, error) {
	f.got = template
	return f.found, nil
}

func TestUpdateMessage(t *testing.T) {
	put := func(repo *fakeMessageRepo, body string) int {
		mux := http.NewServeMux()
		mux.HandleFunc("PUT /api/v1/candidates/{id}/message", NewCandidateHandler(repo).UpdateMessage)
		w := httptest.NewRecorder()
		mux.ServeHTTP(w, httptest.NewRequest("PUT", "/api/v1/candidates/a@x.com/message", strings.NewReader(body)))
		return w.Code
	}

	repo := &fakeMessageRepo{found: true}
	if c := put(repo, `{"candidate_name":"Ana","message_template":"{saudacao}, {nome}"}`); c != http.StatusOK || repo.got != "{saudacao}, {nome}" {
		t.Errorf("template válido: status %d, gravou %q", c, repo.got)
	}
	repo = &fakeMessageRepo{found: true}
	if c := put(repo, `{"message_template":"oi {nmoe}"}`); c != http.StatusBadRequest || repo.got != "" {
		t.Errorf("variável desconhecida devia dar 400 sem gravar: status %d, gravou %q", c, repo.got)
	}
	if c := put(&fakeMessageRepo{}, `{"message_template":""}`); c != http.StatusNotFound {
		t.Errorf("perfil inexistente devia dar 404, deu %d", c)
	}
}
