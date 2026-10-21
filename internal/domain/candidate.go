package domain

import (
	"context"
	"fmt"
	"regexp"
	"time"
)

// DefaultMessageTemplate é o texto enviado ao recrutador quando o perfil não tem
// um próprio. Quem envia (número/e-mail do perfil) não é a pessoa do currículo,
// então o texto avisa que é intermediação e manda responder ao contato dela.
const DefaultMessageTemplate = "{saudacao},\n\nEstou intermediando uma candidatura {vaga}. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número."

// MessageVars são as variáveis aceitas em CandidateProfile.MessageTemplate.
// {vaga} vira "à vaga de <cargo>" (ou "à vaga divulgada" sem cargo).
var MessageVars = []string{"{saudacao}", "{vaga}", "{cargo}", "{nome}", "{contato}"}

const MaxMessageTemplate = 1000

var messageVarRe = regexp.MustCompile(`\{[^{}]*\}`)

// ValidateMessageTemplate recusa texto longo demais e variável desconhecida: um
// {nome} digitado errado sairia literal para o recrutador.
func ValidateMessageTemplate(t string) error {
	if len([]rune(t)) > MaxMessageTemplate {
		return fmt.Errorf("message_template exceeds %d characters", MaxMessageTemplate)
	}
	for _, v := range messageVarRe.FindAllString(t, -1) {
		known := false
		for _, k := range MessageVars {
			if v == k {
				known = true
			}
		}
		if !known {
			return fmt.Errorf("unknown variable %s in message_template (allowed: %v)", v, MessageVars)
		}
	}
	return nil
}

// CandidateProfile é o currículo guardado de um candidato, com o canal por onde
// as candidaturas dele saem. É o que permite ao flush rodar o match sozinho, sem
// ninguém reenviar o PDF.
type CandidateProfile struct {
	ID    string `json:"id"`
	Email string `json:"email,omitempty"`
	Phone string `json:"phone,omitempty"`
	// ResumeB64 nunca sai em JSON: é o PDF inteiro, e as rotas de listagem não
	// têm por que devolver megabytes de anexo.
	ResumeB64  string    `json:"-"`
	ResumeMime string    `json:"resume_mime"`
	Active     bool      `json:"active"`
	UpdatedAt  time.Time `json:"updated_at"`
	// Nome e contato da pessoa do currículo, para a mensagem ao recrutador;
	// MessageTemplate vazio usa DefaultMessageTemplate.
	CandidateName    string `json:"candidate_name"`
	CandidateContact string `json:"candidate_contact"`
	MessageTemplate  string `json:"message_template"`
}

// ProfileID é a identidade do candidato: o e-mail quando existe, senão o
// telefone. Vale como chave primária do perfil e como chave do registro de
// candidaturas já feitas, para que o match manual e o automático compartilhem o
// mesmo histórico.
func ProfileID(email, phone string) string {
	if email != "" {
		return email
	}
	return phone
}

type CandidateRepository interface {
	SaveProfile(ctx context.Context, p *CandidateProfile) error
	ListProfiles(ctx context.Context) ([]CandidateProfile, error)
	DeleteProfile(ctx context.Context, id string) error
	// GetProfile devolve nil, nil quando o perfil não existe.
	GetProfile(ctx context.Context, id string) (*CandidateProfile, error)
	// UpdateMessage devolve false quando o perfil não existe.
	UpdateMessage(ctx context.Context, id, name, contact, template string) (bool, error)
	// AppliedVacancyIDs devolve as vagas às quais o candidato já se candidatou,
	// para não repetir o disparo.
	AppliedVacancyIDs(ctx context.Context, candidateID string) (map[string]bool, error)
	MarkApplied(ctx context.Context, candidateID string, vacancyIDs []string) error
}
