package multillm

import (
	"context"
	"errors"
	"testing"
	"time"

	"api/internal/domain"
)

type fakeLLM struct {
	errs  []error // um por chamada; esgotado = sucesso
	calls int
}

func (f *fakeLLM) next() error {
	f.calls++
	if f.calls <= len(f.errs) {
		return f.errs[f.calls-1]
	}
	return nil
}
func (f *fakeLLM) MatchResume(context.Context, string, string, []string) (*domain.MatchResult, error) {
	return &domain.MatchResult{}, f.next()
}
func (f *fakeLLM) GetEmbeddings(context.Context, []string) ([][]float32, error) { return nil, f.next() }
func (f *fakeLLM) ExtractText(context.Context, string, string) (string, error)  { return "ok", f.next() }

func svc(p, s *fakeLLM) domain.GeminiService {
	backoff = func(int) time.Duration { return 0 }
	return NewFallbackLLMService(p, s)
}

func status(provider string, code int) error {
	return &domain.StatusError{Provider: provider, Code: code}
}

func TestRetrySucceedsOnSecondAttempt(t *testing.T) {
	p, s := &fakeLLM{errs: []error{status("gemini", 503)}}, &fakeLLM{}
	if _, err := svc(p, s).ExtractText(context.Background(), "", ""); err != nil {
		t.Fatal(err)
	}
	if p.calls != 2 || s.calls != 0 {
		t.Fatalf("primary=%d secondary=%d", p.calls, s.calls)
	}
}

func TestPrimaryExhaustedFallsBack(t *testing.T) {
	e := status("gemini", 503)
	p, s := &fakeLLM{errs: []error{e, e, e}}, &fakeLLM{}
	if _, err := svc(p, s).ExtractText(context.Background(), "", ""); err != nil {
		t.Fatal(err)
	}
	if p.calls != 3 || s.calls != 1 {
		t.Fatalf("primary=%d secondary=%d", p.calls, s.calls)
	}
}

func TestGemini429AndAuthErrorsDoNotRetry(t *testing.T) {
	for _, e := range []error{status("gemini", 429), status("gemini", 401)} {
		p, s := &fakeLLM{errs: []error{e}}, &fakeLLM{}
		if _, err := svc(p, s).ExtractText(context.Background(), "", ""); err != nil {
			t.Fatal(err)
		}
		if p.calls != 1 || s.calls != 1 {
			t.Fatalf("%v: primary=%d secondary=%d", e, p.calls, s.calls)
		}
	}
}

func TestDeepseek429Retries(t *testing.T) {
	p := &fakeLLM{errs: []error{status("gemini", 503), status("gemini", 503), status("gemini", 503)}}
	s := &fakeLLM{errs: []error{status("deepseek", 429)}}
	if _, err := svc(p, s).ExtractText(context.Background(), "", ""); err != nil {
		t.Fatal(err)
	}
	if s.calls != 2 {
		t.Fatalf("secondary=%d", s.calls)
	}
}

func TestBothFailReturnsSecondaryError(t *testing.T) {
	want := status("deepseek", 500)
	p := &fakeLLM{errs: []error{errors.New("net"), errors.New("net"), errors.New("net")}}
	s := &fakeLLM{errs: []error{want, want, want}}
	if _, err := svc(p, s).ExtractText(context.Background(), "", ""); err != want {
		t.Fatalf("got %v", err)
	}
	if p.calls != 3 || s.calls != 3 {
		t.Fatalf("primary=%d secondary=%d", p.calls, s.calls)
	}
}

func TestCanceledContextStops(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	p, s := &fakeLLM{errs: []error{context.Canceled}}, &fakeLLM{}
	if _, err := svc(p, s).ExtractText(ctx, "", ""); err == nil {
		t.Fatal("want error")
	}
	if p.calls != 1 || s.calls != 0 {
		t.Fatalf("primary=%d secondary=%d", p.calls, s.calls)
	}
}
