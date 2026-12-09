package prompt

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func useTempFile(t *testing.T) string {
	t.Helper()
	old := MatchFile
	MatchFile = filepath.Join(t.TempDir(), "MatchPrompt.MD")
	t.Cleanup(func() { MatchFile = old })
	return MatchFile
}

func write(t *testing.T, path, content string) {
	t.Helper()
	if err := os.WriteFile(path, []byte(content), 0o644); err != nil {
		t.Fatal(err)
	}
}

func TestBuildMatch_UsesFileOnEveryCall(t *testing.T) {
	path := useTempFile(t)
	write(t, path, "Primeira versão.\nCV: {curriculo}\nVagas:\n{vagas}")

	got := BuildMatch("Fulano, dev Go", []string{"Vaga A", "Vaga B"})
	for _, want := range []string{"Primeira versão.", "CV: Fulano, dev Go", "0: Vaga A\n1: Vaga B", matchContract} {
		if !strings.Contains(got, want) {
			t.Errorf("prompt sem %q:\n%s", want, got)
		}
	}

	// Editado "no bloco de notas": a próxima chamada já usa o texto novo.
	write(t, path, "Segunda versão. {curriculo} {vagas}")
	got = BuildMatch("x", []string{"y"})
	if !strings.Contains(got, "Segunda versão.") || strings.Contains(got, "Primeira versão.") {
		t.Errorf("arquivo editado não foi relido:\n%s", got)
	}
}

func TestBuildMatch_AppendsMissingVariables(t *testing.T) {
	write(t, useTempFile(t), "Só vagas remotas.")

	got := BuildMatch("CURRICULO", []string{"VAGA"})
	ci, vi, ki := strings.Index(got, "CURRICULO"), strings.Index(got, "0: VAGA"), strings.Index(got, matchContract)
	if ci < 0 || vi < 0 || ki < 0 || !(ci < vi && vi < ki) {
		t.Errorf("esperava currículo, vagas e contrato nessa ordem:\n%s", got)
	}
}

func TestBuildMatch_StripsCommentsAndBOM(t *testing.T) {
	write(t, useTempFile(t), "\ufeff<!-- nota pra mim: {curriculo} -->Critério. {vagas}")

	got := BuildMatch("CV", []string{"V"})
	if strings.Contains(got, "nota pra mim") || strings.Contains(got, "\ufeff") {
		t.Errorf("comentário ou BOM vazou para o prompt:\n%s", got)
	}
	// O {curriculo} do comentário não conta: o currículo é acrescentado no fim.
	if !strings.Contains(got, "Currículo do candidato:\nCV") {
		t.Errorf("currículo deveria ter sido acrescentado:\n%s", got)
	}
}

func TestBuildMatch_DoesNotReplaceInsideSubstitutedText(t *testing.T) {
	write(t, useTempFile(t), "{curriculo}\n{vagas}")

	got := BuildMatch("meu cv cita {vagas}", []string{"V"})
	if !strings.Contains(got, "meu cv cita {vagas}") {
		t.Errorf("{vagas} dentro do currículo foi substituído:\n%s", got)
	}
}

func TestBuildMatch_FallsBackToDefault(t *testing.T) {
	path := useTempFile(t)
	defaultBody := strings.TrimSpace(stripComments(DefaultMatch))
	firstLine := strings.SplitN(defaultBody, "\n", 2)[0]

	// Arquivo inexistente.
	if got := BuildMatch("cv", nil); !strings.Contains(got, firstLine) {
		t.Errorf("sem arquivo deveria usar o padrão:\n%s", got)
	}
	// Arquivo vazio ou só com comentário.
	for _, content := range []string{"", "  \n", "<!-- só comentário -->"} {
		write(t, path, content)
		if got := BuildMatch("cv", nil); !strings.Contains(got, firstLine) {
			t.Errorf("conteúdo %q deveria usar o padrão:\n%s", content, got)
		}
	}
}

func TestDefaultMatch_IsValid(t *testing.T) {
	if err := ValidateMatch(DefaultMatch); err != nil {
		t.Fatalf("o prompt padrão é inválido: %v", err)
	}
	body := stripComments(DefaultMatch)
	for _, v := range MatchVars {
		if !strings.Contains(body, v) {
			t.Errorf("o prompt padrão não usa %s", v)
		}
	}
}

func TestValidateMatch(t *testing.T) {
	cases := []struct {
		name    string
		text    string
		wantErr bool
	}{
		{"variáveis conhecidas", "{curriculo} {vagas}", false},
		{"variável com erro de digitação", "{curiculo}", true},
		{"variável desconhecida só no comentário", "<!-- {xyz} --> ok", false},
		{"JSON de exemplo não é variável", `{"a": 1}`, false},
		{"longo demais", strings.Repeat("a", MaxMatchPrompt+1), true},
	}
	for _, c := range cases {
		if err := ValidateMatch(c.text); (err != nil) != c.wantErr {
			t.Errorf("%s: err = %v, wantErr %v", c.name, err, c.wantErr)
		}
	}
}

func TestSaveMatchAndEnsure(t *testing.T) {
	path := useTempFile(t)

	if err := EnsureMatchFile(); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(path); string(b) != DefaultMatch {
		t.Fatal("EnsureMatchFile não gravou o padrão")
	}

	if err := SaveMatch("Novo {vagas}"); err != nil {
		t.Fatal(err)
	}
	// EnsureMatchFile não sobrescreve o que o usuário escreveu.
	if err := EnsureMatchFile(); err != nil {
		t.Fatal(err)
	}
	if got, _ := ReadMatch(); got != "Novo {vagas}" {
		t.Errorf("ReadMatch = %q", got)
	}

	if err := SaveMatch("{errado}"); err == nil {
		t.Error("SaveMatch deveria recusar variável desconhecida")
	}
	if got, _ := ReadMatch(); got != "Novo {vagas}" {
		t.Errorf("save inválido alterou o arquivo: %q", got)
	}

	if err := SaveMatch("   "); err != nil {
		t.Fatal(err)
	}
	if got, _ := ReadMatch(); got != DefaultMatch {
		t.Error("salvar vazio deveria restaurar o padrão")
	}

	// Nenhum temporário largado no diretório.
	entries, _ := os.ReadDir(filepath.Dir(path))
	if len(entries) != 1 {
		t.Errorf("esperava só o MatchPrompt.MD no diretório, achei %d arquivos", len(entries))
	}
}
