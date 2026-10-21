package deepseek

import (
	"context"
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"testing"
)

// fakeDeepSeek responde a cada chamada com o próximo item de replies e guarda
// o corpo das requisições.
func fakeDeepSeek(t *testing.T, replies ...string) (*deepseekClient, *[]map[string]any) {
	t.Helper()
	var reqs []map[string]any
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var body map[string]any
		json.NewDecoder(r.Body).Decode(&body)
		reqs = append(reqs, body)
		if len(reqs) > len(replies) {
			t.Errorf("chamada inesperada nº %d", len(reqs))
			return
		}
		content, _ := json.Marshal(replies[len(reqs)-1])
		w.Write([]byte(`{"choices":[{"message":{"content":` + string(content) + `}}]}`))
	}))
	t.Cleanup(server.Close)
	return &deepseekClient{apiKey: "k", model: "m", apiURL: server.URL, httpClient: server.Client()}, &reqs
}

// imageURLOf devolve o image_url da primeira mensagem da requisição, ou "".
func imageURLOf(req map[string]any) string {
	msg := req["messages"].([]any)[0].(map[string]any)
	parts, ok := msg["content"].([]any)
	if !ok {
		return ""
	}
	for _, p := range parts {
		if iu, ok := p.(map[string]any)["image_url"].(map[string]any); ok {
			return iu["url"].(string)
		}
	}
	return ""
}

func imageOnlyPDFB64(t *testing.T) string {
	t.Helper()
	b, err := os.ReadFile("../../../test_data/pdf_so_imagem.pdf")
	if err != nil {
		t.Fatal(err)
	}
	return base64.StdEncoding.EncodeToString(b)
}

func TestDeepSeekClient_ExtractText(t *testing.T) {
	t.Run("imagem vai para o OCR com visão", func(t *testing.T) {
		cli, reqs := fakeDeepSeek(t, "VAGA: Dev Go\ncontato: rh@empresa.com")

		got, err := cli.ExtractText(context.Background(), "aGVsbG8=", "image/jpeg")
		if err != nil {
			t.Fatalf("expected no error, got: %v", err)
		}
		if !strings.Contains(got, "rh@empresa.com") {
			t.Errorf("expected transcribed text, got %q", got)
		}
		if url := imageURLOf((*reqs)[0]); url != "data:image/jpeg;base64,aGVsbG8=" {
			t.Errorf("unexpected image_url %q", url)
		}
	})

	t.Run("pdf sem texto manda a imagem extraída", func(t *testing.T) {
		cli, reqs := fakeDeepSeek(t, "Fulano de Tal - Desenvolvedor Go")

		got, err := cli.ExtractText(context.Background(), imageOnlyPDFB64(t), "application/pdf")
		if err != nil {
			t.Fatalf("expected no error, got: %v", err)
		}
		if got != "Fulano de Tal - Desenvolvedor Go" {
			t.Errorf("unexpected text %q", got)
		}
		if url := imageURLOf((*reqs)[0]); !strings.HasPrefix(url, "data:image/jpeg;base64,") {
			t.Errorf("expected jpeg data URL, got %q", url)
		}
	})
}

// Antes, currículo sem texto ia vazio no prompt e a resposta era sempre zero
// matches, sem erro nenhum no log.
func TestDeepSeekClient_MatchResumeBlankResumeIsError(t *testing.T) {
	cli, reqs := fakeDeepSeek(t, "") // OCR devolve vazio; matching não pode ser chamado

	if _, err := cli.MatchResume(context.Background(), imageOnlyPDFB64(t), "application/pdf", []string{"vaga"}); err == nil {
		t.Fatal("expected error for resume without text")
	}
	if len(*reqs) != 1 {
		t.Errorf("expected only the OCR call, got %d calls", len(*reqs))
	}
}
