package handler

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/mail"
	"net/url"
	"strings"
	"sync"
	"time"

	"api/internal/config"
	"api/internal/domain"
)

const oauthLifetime = 10 * time.Minute

type oauthProvider struct {
	config.OAuthClient
	authorizeURL, tokenURL, profileURL, scope, sendScope string
}

type oauthAttempt struct {
	provider, browser, verifier string
	expires                     time.Time
}

// OAuthHandler keeps short-lived, single-use authorization attempts on the server.
// Only the provider's verified account profile determines which email is saved.
type OAuthHandler struct {
	repo      domain.CredentialsRepository
	baseURL   string
	providers map[string]oauthProvider
	client    *http.Client
	mu        sync.Mutex
	pending   map[string]oauthAttempt
}

func NewOAuthHandler(repo domain.CredentialsRepository, cfg config.OAuthConfig) *OAuthHandler {
	base := strings.TrimRight(cfg.BaseURL, "/")
	u, err := url.Parse(base)
	if err != nil || u.Host == "" || u.User != nil || u.RawQuery != "" || u.Fragment != "" || u.Path != "" ||
		(u.Scheme != "https" && !(u.Scheme == "http" && (u.Hostname() == "localhost" || u.Hostname() == "127.0.0.1" || u.Hostname() == "::1"))) {
		base = ""
	}
	return &OAuthHandler{
		repo: repo, baseURL: base,
		client:  &http.Client{Timeout: 15 * time.Second, CheckRedirect: func(_ *http.Request, _ []*http.Request) error { return http.ErrUseLastResponse }},
		pending: make(map[string]oauthAttempt),
		providers: map[string]oauthProvider{
			"google": {
				OAuthClient:  cfg.Google,
				authorizeURL: "https://accounts.google.com/o/oauth2/v2/auth",
				tokenURL:     "https://oauth2.googleapis.com/token",
				profileURL:   "https://openidconnect.googleapis.com/v1/userinfo",
				scope:        "openid email https://www.googleapis.com/auth/gmail.send",
				sendScope:    "https://www.googleapis.com/auth/gmail.send",
			},
			"microsoft": {
				OAuthClient:  cfg.Microsoft,
				authorizeURL: "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
				tokenURL:     "https://login.microsoftonline.com/common/oauth2/v2.0/token",
				profileURL:   "https://graph.microsoft.com/v1.0/me?$select=mail,userPrincipalName",
				scope:        "offline_access https://graph.microsoft.com/User.Read https://graph.microsoft.com/Mail.Send",
				sendScope:    "Mail.Send",
			},
		},
	}
}

func (h *OAuthHandler) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("GET /api/v1/oauth/{provider}/start", h.Start)
	mux.HandleFunc("GET /api/v1/oauth/{provider}/callback", h.Callback)
}

func (h *OAuthHandler) provider(name string) (oauthProvider, bool) {
	p, ok := h.providers[name]
	return p, ok && h.baseURL != "" && p.ClientID != "" && p.ClientSecret != ""
}

func (h *OAuthHandler) cookie(provider, value string, maxAge int) *http.Cookie {
	return &http.Cookie{
		Name: "email_oauth_" + provider, Value: value, Path: "/api/v1/oauth/" + provider,
		HttpOnly: true, Secure: strings.HasPrefix(h.baseURL, "https://"), SameSite: http.SameSiteLaxMode, MaxAge: maxAge,
	}
}

func (h *OAuthHandler) result(w http.ResponseWriter, r *http.Request, status, email string) {
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Referrer-Policy", "no-referrer")
	params := url.Values{"oauth": {status}}
	if email != "" {
		params.Set("email", email)
	}
	http.Redirect(w, r, h.baseURL+"/#credenciais?"+params.Encode(), http.StatusSeeOther)
}

func (h *OAuthHandler) Start(w http.ResponseWriter, r *http.Request) {
	name := r.PathValue("provider")
	p, ok := h.provider(name)
	if !ok {
		h.result(w, r, "unavailable", "")
		return
	}
	// Start on the configured host so that the callback receives the same cookie,
	// even if the panel was opened through another local hostname.
	base, _ := url.Parse(h.baseURL)
	if !strings.EqualFold(r.Host, base.Host) {
		http.Redirect(w, r, h.baseURL+"/api/v1/oauth/"+name+"/start", http.StatusSeeOther)
		return
	}
	state, browser, verifier := rand.Text(), rand.Text(), rand.Text()+rand.Text()
	now := time.Now()
	h.mu.Lock()
	for key, attempt := range h.pending {
		if !now.Before(attempt.expires) {
			delete(h.pending, key)
		}
	}
	if len(h.pending) >= 1024 {
		h.mu.Unlock()
		h.result(w, r, "busy", "")
		return
	}
	h.pending[state] = oauthAttempt{provider: name, browser: browser, verifier: verifier, expires: now.Add(oauthLifetime)}
	h.mu.Unlock()
	http.SetCookie(w, h.cookie(name, browser, int(oauthLifetime.Seconds())))
	challenge := sha256.Sum256([]byte(verifier))
	params := url.Values{
		"client_id": {p.ClientID}, "redirect_uri": {h.baseURL + "/api/v1/oauth/" + name + "/callback"},
		"response_type": {"code"}, "scope": {p.scope}, "state": {state},
		"code_challenge": {base64.RawURLEncoding.EncodeToString(challenge[:])}, "code_challenge_method": {"S256"},
		"prompt": {"consent"},
	}
	if name == "google" {
		params.Set("access_type", "offline")
	} else {
		params.Set("response_mode", "query")
	}
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Referrer-Policy", "no-referrer")
	http.Redirect(w, r, p.authorizeURL+"?"+params.Encode(), http.StatusSeeOther)
}

func (h *OAuthHandler) Callback(w http.ResponseWriter, r *http.Request) {
	name := r.PathValue("provider")
	p, ok := h.provider(name)
	if !ok {
		h.result(w, r, "unavailable", "")
		return
	}
	state := r.URL.Query().Get("state")
	cookie, err := r.Cookie("email_oauth_" + name)
	h.mu.Lock()
	attempt, found := h.pending[state]
	valid := found && attempt.provider == name && time.Now().Before(attempt.expires) && err == nil &&
		subtle.ConstantTimeCompare([]byte(cookie.Value), []byte(attempt.browser)) == 1
	if valid {
		delete(h.pending, state)
	}
	h.mu.Unlock()
	if !valid {
		h.result(w, r, "invalid_state", "")
		return
	}
	http.SetCookie(w, h.cookie(name, "", -1))
	if providerError := r.URL.Query().Get("error"); providerError != "" {
		status := "provider_error"
		if providerError == "access_denied" {
			status = "cancelled"
		}
		h.result(w, r, status, "")
		return
	}
	code := r.URL.Query().Get("code")
	if code == "" {
		h.result(w, r, "provider_error", "")
		return
	}
	data := url.Values{
		"grant_type": {"authorization_code"}, "code": {code}, "client_id": {p.ClientID}, "client_secret": {p.ClientSecret},
		"redirect_uri": {h.baseURL + "/api/v1/oauth/" + name + "/callback"}, "code_verifier": {attempt.verifier},
	}
	var token struct {
		AccessToken  string `json:"access_token"`
		RefreshToken string `json:"refresh_token"`
		Scope        string `json:"scope"`
	}
	if err := h.requestJSON(r.Context(), http.MethodPost, p.tokenURL, data, "", &token); err != nil || token.AccessToken == "" {
		h.result(w, r, "provider_error", "")
		return
	}
	if token.Scope != "" && !hasSendScope(token.Scope, p.sendScope) {
		h.result(w, r, "missing_permission", "")
		return
	}
	if token.RefreshToken == "" {
		h.result(w, r, "missing_refresh_token", "")
		return
	}
	var profile struct {
		Email             string `json:"email"`
		EmailVerified     bool   `json:"email_verified"`
		Mail              string `json:"mail"`
		UserPrincipalName string `json:"userPrincipalName"`
	}
	if err := h.requestJSON(r.Context(), http.MethodGet, p.profileURL, nil, token.AccessToken, &profile); err != nil {
		h.result(w, r, "profile_error", "")
		return
	}
	email := profile.Email
	if name == "google" && !profile.EmailVerified {
		email = ""
	}
	if name == "microsoft" {
		email = profile.Mail
		if email == "" {
			email = profile.UserPrincipalName
		}
	}
	address, err := mail.ParseAddress(email)
	if err != nil || address.Address != email {
		h.result(w, r, "profile_error", "")
		return
	}
	creds := &domain.EmailCredentials{Email: email, Provider: name, RefreshToken: token.RefreshToken, ClientID: p.ClientID, ClientSecret: p.ClientSecret}
	if err := h.repo.SaveEmailCredentials(r.Context(), creds); err != nil {
		h.result(w, r, "save_error", "")
		return
	}
	h.result(w, r, "connected", email)
}

func hasSendScope(scopes, required string) bool {
	for _, scope := range strings.Fields(scopes) {
		if scope == required || scope == "https://graph.microsoft.com/"+required {
			return true
		}
	}
	return false
}

func (h *OAuthHandler) requestJSON(ctx context.Context, method, endpoint string, form url.Values, token string, target any) error {
	var body io.Reader
	if form != nil {
		body = strings.NewReader(form.Encode())
	}
	req, err := http.NewRequestWithContext(ctx, method, endpoint, body)
	if err != nil {
		return err
	}
	if form != nil {
		req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	}
	if token != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}
	resp, err := h.client.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("oauth provider returned status %d", resp.StatusCode)
	}
	return json.NewDecoder(io.LimitReader(resp.Body, 1<<20)).Decode(target)
}
