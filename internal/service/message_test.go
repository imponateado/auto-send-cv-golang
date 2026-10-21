package service

import (
	"strings"
	"testing"
	"time"

	"api/internal/domain"
)

func TestApplicationMessage(t *testing.T) {
	sp, err := time.LoadLocation("America/Sao_Paulo")
	if err != nil {
		t.Fatalf("fuso de teste indisponível: %v", err)
	}

	at := func(hour int) time.Time {
		return time.Date(2026, 8, 30, hour, 0, 0, 0, sp)
	}

	cases := []struct {
		name string
		when time.Time
		role string
		want string
	}{
		{"madrugada", at(3), "Dev Backend", "Boa noite,\n\nEstou intermediando uma candidatura à vaga de Dev Backend. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."},
		{"manhã", at(9), "Dev Backend", "Bom dia,\n\nEstou intermediando uma candidatura à vaga de Dev Backend. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."},
		{"meio-dia vira tarde", at(12), "Dev Backend", "Boa tarde,\n\nEstou intermediando uma candidatura à vaga de Dev Backend. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."},
		{"18h vira noite", at(18), "Dev Backend", "Boa noite,\n\nEstou intermediando uma candidatura à vaga de Dev Backend. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."},
		{"sem cargo", at(9), "", "Bom dia,\n\nEstou intermediando uma candidatura à vaga divulgada. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := applicationMessage(nil, tc.role, tc.when); got != tc.want {
				t.Errorf("applicationMessage()\n got: %q\nwant: %q", got, tc.want)
			}
		})
	}

	// A saudação segue o fuso configurado, não o do relógio que chega: 23h em SP
	// é 02h do dia seguinte em UTC, e ainda assim é "Boa noite".
	if got := applicationMessage(nil, "", at(23).UTC()); !strings.HasPrefix(got, "Boa noite,") {
		t.Errorf("saudação ignorou o fuso configurado: %q", got)
	}
}

func TestApplicationMessageTemplate(t *testing.T) {
	now := time.Date(2026, 8, 30, 9, 0, 0, 0, messageTZ)
	p := &domain.CandidateProfile{CandidateName: "Ana", CandidateContact: "5561900000000", MessageTemplate: "{saudacao}! {nome} ({contato}) {vaga}/{cargo}."}
	if got, want := applicationMessage(p, "Dev", now), "Bom dia! Ana (5561900000000) à vaga de Dev/Dev."; got != want {
		t.Errorf("got %q, want %q", got, want)
	}
	// Template vazio cai no padrão; nome vazio some em vez de sair literal.
	if got := applicationMessage(&domain.CandidateProfile{}, "Dev", now); got != applicationMessage(nil, "Dev", now) {
		t.Errorf("template vazio não usou o padrão: %q", got)
	}
	if got := applicationMessage(&domain.CandidateProfile{MessageTemplate: "[{nome}]"}, "", now); got != "[]" {
		t.Errorf("got %q", got)
	}
}

func TestSanitizeRoleUmaLinhaECurto(t *testing.T) {
	if got := sanitizeRole("  Dev\nBackend\tJava  "); got != "Dev Backend Java" {
		t.Errorf("sanitizeRole() = %q", got)
	}
	if got := sanitizeRole(strings.Repeat("ç", 200)); len([]rune(got)) != 80 {
		t.Errorf("sanitizeRole() devolveu %d runas, esperado 80", len([]rune(got)))
	}
	if got := applicationSubject(""); got != "Candidatura" {
		t.Errorf("applicationSubject(\"\") = %q", got)
	}
}
