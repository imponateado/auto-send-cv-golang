package multillm

import (
	"context"
	"errors"
	"log"
	"math/rand"
	"time"

	"api/internal/domain"
)

const maxAttempts = 3

// backoff é a espera antes da tentativa n+1 (variável para o teste não dormir).
var backoff = func(attempt int) time.Duration {
	return time.Duration(attempt)*time.Second + time.Duration(rand.Intn(300))*time.Millisecond
}

type fallbackLLMService struct {
	primary   domain.GeminiService
	secondary domain.GeminiService
}

// NewFallbackLLMService returns a domain.GeminiService that tries primary first
// (up to 3 attempts) and falls back to secondary (up to 3 attempts) if it fails.
func NewFallbackLLMService(primary, secondary domain.GeminiService) domain.GeminiService {
	return &fallbackLLMService{
		primary:   primary,
		secondary: secondary,
	}
}

// retryable: só erro que pode passar sozinho. 429 do Gemini é cota esgotada
// (não passa em segundos), então vai direto pro próximo provider.
func retryable(err error) bool {
	if errors.Is(err, context.Canceled) {
		return false
	}
	var se *domain.StatusError
	if !errors.As(err, &se) {
		return true // rede/timeout
	}
	if se.Code == 429 {
		return se.Provider != "gemini"
	}
	return se.Code >= 500
}

func withRetry[T any](ctx context.Context, name string, fn func() (T, error)) (T, error) {
	var res T
	var err error
	for attempt := 1; attempt <= maxAttempts; attempt++ {
		if res, err = fn(); err == nil {
			return res, nil
		}
		log.Printf("[FallbackLLM] %s tentativa %d/%d falhou: %v", name, attempt, maxAttempts, err)
		if attempt == maxAttempts || !retryable(err) {
			break
		}
		select {
		case <-ctx.Done():
			return res, ctx.Err()
		case <-time.After(backoff(attempt)):
		}
	}
	return res, err
}

// try roda primary e, se esgotar, secondary; devolve o erro do secundário.
func try[T any](ctx context.Context, op string, primary, secondary func() (T, error)) (T, error) {
	res, err := withRetry(ctx, "primary "+op, primary)
	if err == nil {
		return res, nil
	}
	if ctx.Err() != nil {
		return res, err
	}
	log.Printf("[FallbackLLM] Primary %s failed: %v. Falling back to secondary provider...", op, err)
	return withRetry(ctx, "secondary "+op, secondary)
}

func (s *fallbackLLMService) MatchResume(ctx context.Context, fileB64 string, fileMime string, vacancies []string) (*domain.MatchResult, error) {
	return try(ctx, "matching",
		func() (*domain.MatchResult, error) { return s.primary.MatchResume(ctx, fileB64, fileMime, vacancies) },
		func() (*domain.MatchResult, error) { return s.secondary.MatchResume(ctx, fileB64, fileMime, vacancies) })
}

func (s *fallbackLLMService) GetEmbeddings(ctx context.Context, texts []string) ([][]float32, error) {
	return try(ctx, "embeddings",
		func() ([][]float32, error) { return s.primary.GetEmbeddings(ctx, texts) },
		func() ([][]float32, error) { return s.secondary.GetEmbeddings(ctx, texts) })
}

func (s *fallbackLLMService) ExtractText(ctx context.Context, fileB64 string, fileMime string) (string, error) {
	return try(ctx, "text extraction",
		func() (string, error) { return s.primary.ExtractText(ctx, fileB64, fileMime) },
		func() (string, error) { return s.secondary.ExtractText(ctx, fileB64, fileMime) })
}
