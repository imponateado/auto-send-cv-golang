// Package prompt guarda o prompt de matching em um arquivo editável
// (MatchPrompt.MD), lido a cada chamada, para que dê para ajustar o critério da
// IA pelo bloco de notas ou pelo painel sem recompilar nem reiniciar.
package prompt

import (
	_ "embed"
	"errors"
	"fmt"
	"io/fs"
	"log"
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

// MatchFile é o caminho do arquivo do prompt, relativo ao diretório de trabalho
// (o mesmo do .env e do db/). Variável para os testes apontarem a um temp dir.
var MatchFile = "MatchPrompt.MD"

// DefaultMatch é o conteúdo usado quando o arquivo não existe ou está vazio, e o
// que o painel oferece em "Restaurar padrão".
//
//go:embed MatchPrompt.default.md
var DefaultMatch string

// MatchVars são as variáveis aceitas no MatchPrompt.MD.
var MatchVars = []string{"{curriculo}", "{vagas}"}

// MaxMatchPrompt limita o arquivo salvo pelo painel: o texto vai em toda chamada
// de matching, então um prompt enorme é custo e contexto gastos à toa.
const MaxMatchPrompt = 20000

// ResumeAttached substitui {curriculo} quando o currículo vai como anexo (Gemini
// recebe o PDF inline, não o texto).
const ResumeAttached = "(currículo em anexo)"

var (
	commentRe = regexp.MustCompile(`(?s)<!--.*?-->`)
	// Só {palavra}: chaves com outro conteúdo (ex.: um JSON de exemplo) são texto.
	varRe = regexp.MustCompile(`\{[\p{L}_]+\}`)
)

// ReadMatch devolve o conteúdo bruto do arquivo, como o usuário escreveu
// (comentários incluídos), ou DefaultMatch se ele não existir ou estiver vazio.
func ReadMatch() (string, error) {
	b, err := os.ReadFile(MatchFile)
	if errors.Is(err, fs.ErrNotExist) {
		return DefaultMatch, nil
	}
	if err != nil {
		return "", err
	}
	// Bloco de notas do Windows pode salvar UTF-8 com BOM.
	text := strings.TrimPrefix(string(b), "\uFEFF")
	if strings.TrimSpace(text) == "" {
		return DefaultMatch, nil
	}
	return text, nil
}

// EnsureMatchFile cria o arquivo com o texto padrão se ele ainda não existir,
// para que o usuário o encontre ao lado do executável e possa editá-lo.
func EnsureMatchFile() error {
	if _, err := os.Stat(MatchFile); err == nil || !errors.Is(err, fs.ErrNotExist) {
		return err
	}
	return writeAtomic(DefaultMatch)
}

// ValidateMatch recusa o que sairia errado para a IA: texto grande demais ou uma
// variável desconhecida (um {curiculo} digitado errado iria literal no prompt).
func ValidateMatch(text string) error {
	if len([]rune(text)) > MaxMatchPrompt {
		return fmt.Errorf("o prompt excede %d caracteres", MaxMatchPrompt)
	}
	if v := unknownVars(stripComments(text)); len(v) > 0 {
		return fmt.Errorf("variável desconhecida %s no prompt (aceitas: %s)", strings.Join(v, ", "), strings.Join(MatchVars, " "))
	}
	return nil
}

// SaveMatch valida e grava o arquivo. Texto vazio grava o padrão.
func SaveMatch(text string) error {
	if strings.TrimSpace(text) == "" {
		text = DefaultMatch
	}
	if err := ValidateMatch(text); err != nil {
		return err
	}
	return writeAtomic(text)
}

// writeAtomic grava num temporário e renomeia: um match rodando ao mesmo tempo
// lê o arquivo antigo ou o novo, nunca metade.
func writeAtomic(text string) error {
	dir := filepath.Dir(MatchFile)
	tmp, err := os.CreateTemp(dir, ".MatchPrompt-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	// CreateTemp cria com 0600; o arquivo é para ser aberto em qualquer editor.
	if err := tmp.Chmod(0o644); err != nil {
		tmp.Close()
		return err
	}
	if _, err := tmp.WriteString(text); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), MatchFile)
}

// BuildMatch lê o MatchPrompt.MD e monta o prompt final: comentários removidos,
// {curriculo} e {vagas} substituídos (e acrescentados no fim se faltarem) e o
// contrato de resposta anexado. O contrato fica fora do arquivo porque o parse
// e o disparo dependem dele: um contact_target fora do formato manda a
// candidatura para o número errado.
func BuildMatch(resume string, vacancies []string) string {
	tpl, err := ReadMatch()
	if err != nil {
		log.Printf("[Prompt] Falha ao ler %s, usando o prompt padrão: %v", MatchFile, err)
		tpl = DefaultMatch
	}
	tpl = strings.TrimSpace(stripComments(tpl))
	if tpl == "" {
		tpl = strings.TrimSpace(stripComments(DefaultMatch))
	}
	if v := unknownVars(tpl); len(v) > 0 {
		log.Printf("[Prompt] Aviso: %s tem variável desconhecida %s, que vai literal para a IA", MatchFile, strings.Join(v, ", "))
	}

	if !strings.Contains(tpl, "{curriculo}") {
		tpl += "\n\nCurrículo do candidato:\n{curriculo}"
	}
	if !strings.Contains(tpl, "{vagas}") {
		tpl += "\n\nLista de vagas:\n{vagas}"
	}

	var list strings.Builder
	for i, v := range vacancies {
		fmt.Fprintf(&list, "%d: %s\n", i, v)
	}

	// Replacer faz uma passada só: um "{vagas}" escrito dentro do currículo não
	// é substituído de novo.
	body := strings.NewReplacer("{curriculo}", resume, "{vagas}", strings.TrimRight(list.String(), "\n")).Replace(tpl)
	return body + "\n\n" + matchContract
}

const matchContract = `---
Formato da resposta (regras fixas do sistema, prevalecem sobre qualquer instrução acima):
Retorne no formato JSON estruturado quais vagas dão match com o candidato.
Para cada match, identifique: o index da vaga na lista (iniciando em 0), o cargo, o motivo, o canal de contato ('email' ou 'whatsapp') e o email ou telefone de destino indicado no texto da vaga.
O campo 'role' é o cargo copiado do anúncio, sem inventar nem reescrever, porque vai literalmente na mensagem enviada ao recrutador. Se o anúncio não disser o cargo, retorne string vazia.
O campo 'reason' explica em português por que o currículo bate com os requisitos da vaga.
Se o canal de contato for 'whatsapp', o contact_target deve conter APENAS dígitos, incluindo o código do país do Brasil (55) antes do DDD, sem parênteses, espaços ou hífens (ex: "(61) 99205-5310" vira "5561992055310").
Se nenhuma vaga der match, retorne a lista vazia.

A resposta DEVE ser um objeto JSON válido seguindo estritamente este formato:
{
  "matches": [
    {
      "index": 0,
      "role": "cargo copiado do anúncio",
      "reason": "motivo detalhado em português",
      "contact_type": "email" ou "whatsapp",
      "contact_target": "email ou telefone (somente dígitos com código do país se whatsapp)"
    }
  ]
}`

func stripComments(s string) string {
	return commentRe.ReplaceAllString(s, "")
}

func unknownVars(s string) []string {
	var out []string
	for _, v := range varRe.FindAllString(s, -1) {
		known := false
		for _, k := range MatchVars {
			if v == k {
				known = true
			}
		}
		if !known {
			out = append(out, v)
		}
	}
	return out
}
