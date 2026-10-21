package handler

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
	"time"

	"api/internal/config"
	"api/internal/domain"
)

type oauthTransport func(*http.Request) (*http.Response, error)

func (f oauthTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func oauthTestHandler(repo domain.CredentialsRepository) (*OAuthHandler, *http.ServeMux) {
	client := config.OAuthClient{ClientID: "app-id", ClientSecret: "app-secret"}
	h := NewOAuthHandler(repo, config.OAuthConfig{BaseURL: "https://panel.example", Google: client, Microsoft: client})
	mux := http.NewServeMux()
	h.RegisterRoutes(mux)
	return h, mux
}

func oauthStart(t *testing.T, mux *http.ServeMux, provider string) (url.Values, *http.Cookie) {
	t.Helper()
	w := httptest.NewRecorder()
	mux.ServeHTTP(w, httptest.NewRequest("GET", "https://panel.example/api/v1/oauth/"+provider+"/start", nil))
	if w.Code != http.StatusSeeOther {
		t.Fatalf("start status: %d", w.Code)
	}
	u, err := url.Parse(w.Header().Get("Location"))
	if err != nil {
		t.Fatal(err)
	}
	cookies := w.Result().Cookies()
	if len(cookies) != 1 {
		t.Fatalf("expected browser cookie, got %v", cookies)
	}
	cookie := cookies[0]
	if !cookie.HttpOnly || !cookie.Secure || cookie.SameSite != http.SameSiteLaxMode || cookie.MaxAge != 600 {
		t.Fatalf("unsafe session cookie: %+v", cookie)
	}
	return u.Query(), cookie
}

func oauthCallback(mux *http.ServeMux, provider string, params url.Values, cookie *http.Cookie) *httptest.ResponseRecorder {
	r := httptest.NewRequest("GET", "https://panel.example/api/v1/oauth/"+provider+"/callback?"+params.Encode(), nil)
	if cookie != nil {
		r.AddCookie(cookie)
	}
	w := httptest.NewRecorder()
	mux.ServeHTTP(w, r)
	return w
}

func oauthResult(t *testing.T, w *httptest.ResponseRecorder, want string) url.Values {
	t.Helper()
	if w.Code != http.StatusSeeOther {
		t.Fatalf("callback status: %d", w.Code)
	}
	u, err := url.Parse(w.Header().Get("Location"))
	if err != nil {
		t.Fatal(err)
	}
	if u.Host != "panel.example" || !strings.HasPrefix(u.Fragment, "credenciais?") {
		t.Fatalf("unexpected return URL: %s", u)
	}
	params, _ := url.ParseQuery(strings.TrimPrefix(u.Fragment, "credenciais?"))
	if params.Get("oauth") != want {
		t.Fatalf("got result %q, want %q", params.Get("oauth"), want)
	}
	if w.Header().Get("Cache-Control") != "no-store" {
		t.Fatal("callback must not be cached")
	}
	for _, secret := range []string{"app-secret", "refresh-secret", "access-secret", "auth-code"} {
		if strings.Contains(w.Header().Get("Location")+w.Body.String(), secret) {
			t.Fatal("callback leaked secret")
		}
	}
	return params
}

func TestOAuthConnect(t *testing.T) {
	for _, provider := range []string{"google", "microsoft"} {
		t.Run(provider, func(t *testing.T) {
			var saved *domain.EmailCredentials
			h, mux := oauthTestHandler(&mockCredsRepo{saveFn: func(_ context.Context, creds *domain.EmailCredentials) error { saved = creds; return nil }})
			params, cookie := oauthStart(t, mux, provider)
			if params.Get("client_id") != "app-id" || params.Get("response_type") != "code" || params.Get("state") == "" || params.Get("code_challenge_method") != "S256" || params.Get("prompt") != "consent" {
				t.Fatalf("invalid authorization parameters: %v", params)
			}
			if params.Get("client_secret") != "" {
				t.Fatal("secret in authorization URL")
			}
			if provider == "google" && params.Get("access_type") != "offline" {
				t.Fatal("missing offline access")
			}
			if !strings.Contains(params.Get("scope"), h.providers[provider].sendScope) {
				t.Fatal("missing send scope")
			}
			requests := 0
			h.client.Transport = oauthTransport(func(r *http.Request) (*http.Response, error) {
				requests++
				body := ""
				if requests == 1 {
					if r.URL.String() != h.providers[provider].tokenURL || r.Method != "POST" {
						t.Fatalf("unexpected token request: %v", r.URL)
					}
					if err := r.ParseForm(); err != nil {
						t.Fatal(err)
					}
					if r.Form.Get("code") != "auth-code" || r.Form.Get("grant_type") != "authorization_code" || r.Form.Get("client_secret") != "app-secret" || r.Form.Get("client_id") != "app-id" || r.Form.Get("redirect_uri") != params.Get("redirect_uri") {
						t.Fatal("incorrect code exchange")
					}
					verifier := r.Form.Get("code_verifier")
					challenge := sha256.Sum256([]byte(verifier))
					if len(verifier) < 43 || base64.RawURLEncoding.EncodeToString(challenge[:]) != params.Get("code_challenge") {
						t.Fatal("invalid PKCE verifier")
					}
					body = fmt.Sprintf(`{"access_token":"access-secret","refresh_token":"refresh-secret","scope":%q}`, h.providers[provider].scope)
				} else {
					if r.URL.String() != h.providers[provider].profileURL || r.Header.Get("Authorization") != "Bearer access-secret" {
						t.Fatal("incorrect profile request")
					}
					body = `{"email":"candidate@example.com","email_verified":true,"mail":"candidate@example.com","userPrincipalName":"other@example.com"}`
				}
				return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(body)), Header: make(http.Header)}, nil
			})
			callback := url.Values{"state": {params.Get("state")}, "code": {"auth-code"}, "email": {"attacker@example.com"}}
			w := oauthCallback(mux, provider, callback, cookie)
			result := oauthResult(t, w, "connected")
			if saved == nil || saved.Email != "candidate@example.com" || saved.Provider != provider || saved.RefreshToken != "refresh-secret" || saved.ClientSecret != "app-secret" || result.Get("email") != saved.Email {
				t.Fatalf("incorrect saved account: %+v", saved)
			}
			if requests != 2 {
				t.Fatalf("expected 2 requests, got %d", requests)
			}
			if cookies := w.Result().Cookies(); len(cookies) != 1 || cookies[0].MaxAge != -1 {
				t.Fatal("session cookie not cleared")
			}
			oauthResult(t, oauthCallback(mux, provider, callback, cookie), "invalid_state")
			if requests != 2 {
				t.Fatal("replayed code reached provider")
			}
		})
	}
}

func TestOAuthRejectsInvalidState(t *testing.T) {
	for _, scenario := range []string{"missing state", "wrong state", "missing cookie", "wrong cookie", "expired", "wrong provider"} {
		t.Run(scenario, func(t *testing.T) {
			h, mux := oauthTestHandler(&mockCredsRepo{saveFn: func(context.Context, *domain.EmailCredentials) error { t.Fatal("saved invalid session"); return nil }})
			h.client.Transport = oauthTransport(func(*http.Request) (*http.Response, error) {
				t.Fatal("invalid session reached provider")
				return nil, nil
			})
			params, cookie := oauthStart(t, mux, "google")
			provider, state := "google", params.Get("state")
			switch scenario {
			case "missing state":
				state = ""
			case "wrong state":
				state = "unknown"
			case "missing cookie":
				cookie = nil
			case "wrong cookie":
				cookie.Value = "another-browser"
			case "expired":
				attempt := h.pending[state]
				attempt.expires = time.Now().Add(-time.Minute)
				h.pending[state] = attempt
			case "wrong provider":
				provider = "microsoft"
				cookie.Name = "email_oauth_microsoft"
			}
			oauthResult(t, oauthCallback(mux, provider, url.Values{"state": {state}, "code": {"auth-code"}}, cookie), "invalid_state")
		})
	}
}

func TestOAuthFailureResults(t *testing.T) {
	cases := []struct {
		name, provider, callbackError, token, profile, want string
		tokenStatus                                         int
		saveError                                           bool
	}{
		{name: "cancelled", callbackError: "access_denied", want: "cancelled"},
		{name: "provider denied", callbackError: "server_error", want: "provider_error"},
		{name: "token failure", tokenStatus: 400, token: `{"error":"secret provider details"}`, want: "provider_error"},
		{name: "invalid token JSON", token: `broken`, want: "provider_error"},
		{name: "no access token", token: `{}`, want: "provider_error"},
		{name: "no refresh token", token: `{"access_token":"access-secret"}`, want: "missing_refresh_token"},
		{name: "no send permission", token: `{"access_token":"access-secret","refresh_token":"refresh-secret","scope":"openid email"}`, want: "missing_permission"},
		{name: "unverified email", profile: `{"email":"candidate@example.com","email_verified":false}`, want: "profile_error"},
		{name: "missing email", profile: `{}`, want: "profile_error"},
		{name: "invalid profile", profile: `broken`, want: "profile_error"},
		{name: "save failed", saveError: true, want: "save_error"},
		{name: "microsoft UPN fallback", provider: "microsoft", profile: `{"mail":null,"userPrincipalName":"candidate@example.com"}`, want: "connected"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			provider := tc.provider
			if provider == "" {
				provider = "google"
			}
			saved := false
			h, mux := oauthTestHandler(&mockCredsRepo{saveFn: func(context.Context, *domain.EmailCredentials) error {
				saved = true
				if tc.saveError {
					return fmt.Errorf("private database error")
				}
				return nil
			}})
			params, cookie := oauthStart(t, mux, provider)
			h.client.Transport = oauthTransport(func(r *http.Request) (*http.Response, error) {
				if tc.callbackError != "" {
					t.Fatal("cancelled flow reached provider")
				}
				body, status := tc.token, tc.tokenStatus
				if status == 0 {
					status = 200
				}
				if body == "" {
					body = `{"access_token":"access-secret","refresh_token":"refresh-secret"}`
				}
				if r.Method == "GET" {
					body = tc.profile
					if body == "" {
						body = `{"email":"candidate@example.com","email_verified":true}`
					}
				}
				return &http.Response{StatusCode: status, Body: io.NopCloser(strings.NewReader(body)), Header: make(http.Header)}, nil
			})
			oauthResult(t, oauthCallback(mux, provider, url.Values{"state": {params.Get("state")}, "code": {"auth-code"}, "error": {tc.callbackError}}, cookie), tc.want)
			if saved != (tc.saveError || tc.want == "connected") {
				t.Fatalf("unexpected credential persistence: %v", saved)
			}
		})
	}
}

func TestOAuthConfigurationAndCanonicalHost(t *testing.T) {
	h, mux := oauthTestHandler(&mockCredsRepo{})
	w := httptest.NewRecorder()
	mux.ServeHTTP(w, httptest.NewRequest("GET", "http://alias.example/api/v1/oauth/google/start", nil))
	if w.Header().Get("Location") != "https://panel.example/api/v1/oauth/google/start" || len(w.Result().Cookies()) != 0 {
		t.Fatal("must start on configured host")
	}
	for _, provider := range []string{"unknown", "google"} {
		delete(h.providers, "google")
		w = httptest.NewRecorder()
		mux.ServeHTTP(w, httptest.NewRequest("GET", "https://panel.example/api/v1/oauth/"+provider+"/start", nil))
		oauthResult(t, w, "unavailable")
	}
	for _, base := range []string{"http://public.example", "https://example.com/path", "//evil.example", "https://user:pass@example.com", "https://example.com?foo=bar"} {
		h := NewOAuthHandler(&mockCredsRepo{}, config.OAuthConfig{BaseURL: base, Google: config.OAuthClient{ClientID: "id", ClientSecret: "secret"}})
		if _, ok := h.provider("google"); ok {
			t.Fatalf("accepted invalid base: %s", base)
		}
	}
}
