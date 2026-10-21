package pdf

import (
	"bytes"
	"encoding/base64"
	"fmt"
	"image"
	"image/jpeg"
	"io"
	"strings"

	"github.com/ledongthuc/pdf"
)

// ExtractTextFromBase64 decodes base64Str and, if mimeType is a PDF, parses its
// pages into plain text; for text/* or octet-stream it returns the decoded bytes
// as-is. Returns the extracted text, or an error if decoding or PDF parsing
// fails.
func ExtractTextFromBase64(base64Str string, mimeType string) (string, error) {
	if idx := strings.Index(base64Str, ","); idx != -1 {
		base64Str = base64Str[idx+1:]
	}
	base64Str = strings.Join(strings.Fields(base64Str), "")

	decodedBytes, err := base64.StdEncoding.DecodeString(base64Str)
	if err != nil {
		return "", fmt.Errorf("failed to decode base64: %w", err)
	}

	if strings.Contains(mimeType, "text/") || mimeType == "application/octet-stream" {
		return string(decodedBytes), nil
	}

	readerAt := bytes.NewReader(decodedBytes)
	size := int64(len(decodedBytes))

	pdfReader, err := pdf.NewReader(readerAt, size)
	if err != nil {
		return "", fmt.Errorf("failed to parse PDF document: %w", err)
	}

	var textBuilder strings.Builder
	numPages := pdfReader.NumPage()
	for i := 1; i <= numPages; i++ {
		page := pdfReader.Page(i)
		if page.V.IsNull() {
			continue
		}
		text, err := page.GetPlainText(nil)
		if err != nil {
			continue
		}
		textBuilder.WriteString(text)
		textBuilder.WriteString("\n")
	}

	return textBuilder.String(), nil
}

// PageImage é uma imagem embutida numa página do PDF, já recodificada em JPEG
// e em base64, pronta para ir num data URL.
type PageImage struct {
	Mime string
	B64  string
}

// PageImages devolve as imagens embutidas nas páginas do PDF. Serve ao OCR de
// PDFs sem camada de texto (currículo exportado do Canva como imagem), para
// provedores que leem imagem mas não PDF.
func PageImages(base64Str string) (images []PageImage, err error) {
	if idx := strings.Index(base64Str, ","); idx != -1 {
		base64Str = base64Str[idx+1:]
	}
	decodedBytes, err := base64.StdEncoding.DecodeString(strings.Join(strings.Fields(base64Str), ""))
	if err != nil {
		return nil, fmt.Errorf("failed to decode base64: %w", err)
	}

	// A lib entra em pânico em filtro/predictor que não conhece em vez de
	// devolver erro; aqui isso vira erro para o chamador.
	defer func() {
		if r := recover(); r != nil {
			images, err = nil, fmt.Errorf("falha ao ler imagem do PDF: %v", r)
		}
	}()

	pdfReader, err := pdf.NewReader(bytes.NewReader(decodedBytes), int64(len(decodedBytes)))
	if err != nil {
		return nil, fmt.Errorf("failed to parse PDF document: %w", err)
	}

	for i := 1; i <= pdfReader.NumPage(); i++ {
		page := pdfReader.Page(i)
		if page.V.IsNull() {
			continue
		}
		xobjects := page.Resources().Key("XObject")
		for _, name := range xobjects.Keys() {
			v := xobjects.Key(name)
			if v.Key("Subtype").Name() != "Image" {
				continue
			}
			img, err := decodeImageXObject(v)
			if err != nil {
				return nil, fmt.Errorf("página %d, imagem %s: %w", i, name, err)
			}
			var buf bytes.Buffer
			if err := jpeg.Encode(&buf, img, &jpeg.Options{Quality: 90}); err != nil {
				return nil, fmt.Errorf("failed to encode jpeg: %w", err)
			}
			images = append(images, PageImage{Mime: "image/jpeg", B64: base64.StdEncoding.EncodeToString(buf.Bytes())})
		}
	}

	if len(images) == 0 {
		return nil, fmt.Errorf("PDF não tem texto nem imagens")
	}
	return images, nil
}

// decodeImageXObject cobre só o caso que aparece na prática: pixels crus de 8
// bits, RGB ou cinza, comprimidos com Flate.
// shortcut: JPEG embutido (DCTDecode), CMYK e paleta dão erro; implementar se aparecer currículo assim.
func decodeImageXObject(v pdf.Value) (image.Image, error) {
	if f := v.Key("Filter").Name(); f != "FlateDecode" {
		return nil, fmt.Errorf("filtro de imagem não suportado: %q", f)
	}
	if bpc := v.Key("BitsPerComponent").Int64(); bpc != 8 {
		return nil, fmt.Errorf("BitsPerComponent não suportado: %d", bpc)
	}

	w, h := int(v.Key("Width").Int64()), int(v.Key("Height").Int64())
	if w <= 0 || h <= 0 {
		return nil, fmt.Errorf("dimensões inválidas: %dx%d", w, h)
	}
	rect := image.Rect(0, 0, w, h)

	rd := v.Reader()
	defer rd.Close()

	switch cs := v.Key("ColorSpace").Name(); cs {
	case "DeviceGray":
		img := image.NewGray(rect)
		if _, err := io.ReadFull(rd, img.Pix); err != nil {
			return nil, fmt.Errorf("falha ao ler pixels: %w", err)
		}
		return img, nil
	case "DeviceRGB":
		rgb := make([]byte, w*h*3)
		if _, err := io.ReadFull(rd, rgb); err != nil {
			return nil, fmt.Errorf("falha ao ler pixels: %w", err)
		}
		img := image.NewRGBA(rect)
		for p, q := 0, 0; p < len(rgb); p, q = p+3, q+4 {
			img.Pix[q], img.Pix[q+1], img.Pix[q+2], img.Pix[q+3] = rgb[p], rgb[p+1], rgb[p+2], 0xff
		}
		return img, nil
	default:
		return nil, fmt.Errorf("espaço de cor não suportado: %q", cs)
	}
}
