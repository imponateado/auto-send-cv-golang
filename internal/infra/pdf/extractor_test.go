package pdf

import (
	"bytes"
	"compress/zlib"
	"encoding/base64"
	"fmt"
	"image/jpeg"
	"strings"
	"testing"
)

// imageOnlyPDF monta um PDF de uma página cujo único conteúdo é uma imagem RGB
// Flate de w x h, como o Canva exporta currículos "achatados".
func imageOnlyPDF(t *testing.T, w, h int) []byte {
	t.Helper()
	var px bytes.Buffer
	zw := zlib.NewWriter(&px)
	zw.Write(bytes.Repeat([]byte{0x20, 0x40, 0x80}, w*h))
	zw.Close()

	objs := []string{
		"<< /Type /Catalog /Pages 2 0 R >>",
		"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
		fmt.Sprintf("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 %d %d] /Resources << /XObject << /Im1 4 0 R >> >> /Contents 5 0 R >>", w, h),
		fmt.Sprintf("<< /Type /XObject /Subtype /Image /Width %d /Height %d /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length %d >>\nstream\n%s\nendstream", w, h, px.Len(), px.String()),
		fmt.Sprintf("<< /Length %d >>\nstream\nq %d 0 0 %d 0 0 cm /Im1 Do Q\nendstream", len(fmt.Sprintf("q %d 0 0 %d 0 0 cm /Im1 Do Q", w, h)), w, h),
	}

	var b bytes.Buffer
	b.WriteString("%PDF-1.4\n")
	offsets := make([]int, len(objs))
	for i, o := range objs {
		offsets[i] = b.Len()
		fmt.Fprintf(&b, "%d 0 obj\n%s\nendobj\n", i+1, o)
	}
	xref := b.Len()
	fmt.Fprintf(&b, "xref\n0 %d\n0000000000 65535 f \n", len(objs)+1)
	for _, off := range offsets {
		fmt.Fprintf(&b, "%010d 00000 n \n", off)
	}
	fmt.Fprintf(&b, "trailer\n<< /Size %d /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n", len(objs)+1, xref)
	return b.Bytes()
}

func TestPageImages(t *testing.T) {
	b64 := base64.StdEncoding.EncodeToString(imageOnlyPDF(t, 40, 30))

	// Pré-condição do cenário real: o parser de texto não acha nada.
	if text, err := ExtractTextFromBase64(b64, "application/pdf"); err != nil || strings.TrimSpace(text) != "" {
		t.Fatalf("expected blank text from image-only PDF, got %q, err %v", text, err)
	}

	imgs, err := PageImages(b64)
	if err != nil {
		t.Fatalf("PageImages: %v", err)
	}
	if len(imgs) != 1 || imgs[0].Mime != "image/jpeg" {
		t.Fatalf("expected 1 jpeg, got %+v", imgs)
	}
	raw, _ := base64.StdEncoding.DecodeString(imgs[0].B64)
	img, err := jpeg.Decode(bytes.NewReader(raw))
	if err != nil {
		t.Fatalf("jpeg inválido: %v", err)
	}
	if got := img.Bounds().Size(); got.X != 40 || got.Y != 30 {
		t.Errorf("expected 40x30, got %v", got)
	}
}

func TestPageImagesUnsupportedFilterIsError(t *testing.T) {
	pdfBytes := bytes.Replace(imageOnlyPDF(t, 4, 4), []byte("/FlateDecode"), []byte("/DCTDecode  "), 1)
	if _, err := PageImages(base64.StdEncoding.EncodeToString(pdfBytes)); err == nil {
		t.Fatal("expected error for DCTDecode image")
	}
}
