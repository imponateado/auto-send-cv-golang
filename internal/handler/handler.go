package handler

import (
	"log"
	"net/http"
	"runtime/debug"
	"time"

	_ "api/docs"

	httpSwagger "github.com/swaggo/http-swagger"
)

type responseWriter struct {
	http.ResponseWriter
	statusCode int
}

func newResponseWriter(w http.ResponseWriter) *responseWriter {
	return &responseWriter{w, http.StatusOK}
}

func (rw *responseWriter) WriteHeader(code int) {
	rw.statusCode = code
	rw.ResponseWriter.WriteHeader(code)
}

// RegisterRoutes registra as rotas de procHandler, credsHandler, candHandler e
// groupHandler no
// mux, envolvidas em logging/recovery/CORS. Retorna o http.Handler final pronto
// para ser servido.
func RegisterRoutes(mux *http.ServeMux, procHandler *ProcessorHandler, credsHandler *CredentialsHandler, candHandler *CandidateHandler, groupHandler *GroupWatchHandler) http.Handler {
	mux.HandleFunc("POST /api/v1/vacancies/clear", procHandler.Clear)
	mux.HandleFunc("GET /api/v1/vacancies", procHandler.List)
	mux.HandleFunc("DELETE /api/v1/vacancies/{id}", procHandler.DeleteVacancy)
	mux.HandleFunc("POST /api/v1/match", procHandler.Match)
	mux.HandleFunc("GET /api/v1/matches", procHandler.ListMatches)
	mux.HandleFunc("GET /api/v1/matches/{id}", procHandler.GetMatchRecord)
	mux.HandleFunc("DELETE /api/v1/matches/{id}", procHandler.DeleteMatch)

	mux.HandleFunc("POST /api/v1/candidates", candHandler.SaveProfile)
	mux.HandleFunc("GET /api/v1/candidates", candHandler.ListProfiles)
	mux.HandleFunc("DELETE /api/v1/candidates/{id}", candHandler.DeleteProfile)
	mux.HandleFunc("PUT /api/v1/candidates/{id}/message", candHandler.UpdateMessage)
	mux.HandleFunc("GET /api/v1/candidates/default-message", candHandler.DefaultMessage)

	mux.HandleFunc("POST /api/v1/credentials", credsHandler.RegisterCredentials)
	mux.HandleFunc("GET /api/v1/credentials", credsHandler.ListCredentials)
	mux.HandleFunc("GET /api/v1/credentials/{email}", credsHandler.GetCredentials)
	mux.HandleFunc("DELETE /api/v1/credentials/{email}", credsHandler.DeleteCredentials)
	mux.HandleFunc("GET /api/v1/whatsapp/connections", credsHandler.ListWhatsAppConnections)
	mux.HandleFunc("GET /api/v1/whatsapp/qr", credsHandler.GetWhatsAppQR)
	mux.HandleFunc("GET /api/v1/whatsapp/status", credsHandler.GetWhatsAppStatus)
	mux.HandleFunc("POST /api/v1/whatsapp/disconnect", credsHandler.DisconnectWhatsApp)

	mux.HandleFunc("GET /api/v1/whatsapp/groups", groupHandler.ListGroups)
	mux.HandleFunc("GET /api/v1/whatsapp/groups/watched", groupHandler.GetWatchedGroups)
	mux.HandleFunc("PUT /api/v1/whatsapp/groups/watched", groupHandler.SetWatchedGroups)
	mux.HandleFunc("DELETE /api/v1/whatsapp/groups/watched", groupHandler.UnwatchAllGroups)
	mux.HandleFunc("GET /api/v1/whatsapp/groups/watched-phones", groupHandler.ListWatchedPhones)
	mux.HandleFunc("POST /api/v1/whatsapp/groups/flush", groupHandler.FlushNow)
	mux.HandleFunc("GET /api/v1/whatsapp/groups/status", groupHandler.Status)

	mux.Handle("GET /swagger/", httpSwagger.WrapHandler)

	var handler http.Handler = mux
	handler = loggingMiddleware(handler)
	handler = recoveryMiddleware(handler)
	handler = corsMiddleware(handler)

	return handler
}

// corsMiddleware wraps next, adding permissive CORS headers and short-circuiting
// OPTIONS preflight requests with a 204. Returns the wrapping http.Handler.
func corsMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Access-Control-Allow-Origin", "*")
		w.Header().Set("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, OPTIONS")
		w.Header().Set("Access-Control-Allow-Headers", "Content-Type")

		if r.Method == http.MethodOptions {
			w.WriteHeader(http.StatusNoContent)
			return
		}

		next.ServeHTTP(w, r)
	})
}

func loggingMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start := time.Now()
		rw := newResponseWriter(w)

		next.ServeHTTP(rw, r)

		log.Printf("[HTTP] %s %s - Status: %d - Duration: %v - IP: %s",
			r.Method, r.URL.Path, rw.statusCode, time.Since(start), r.RemoteAddr)
	})
}

func recoveryMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		defer func() {
			if err := recover(); err != nil {
				log.Printf("[PANIC RECOVERED] error: %v\nstacktrace:\n%s", err, debug.Stack())
				respondWithError(w, http.StatusInternalServerError, "Internal Server Error")
			}
		}()

		next.ServeHTTP(w, r)
	})
}
