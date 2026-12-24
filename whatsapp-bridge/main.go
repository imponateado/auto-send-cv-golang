// whatsapp-bridge expõe o whatsmeow ao AutoSendCv (.NET) por stdin/stdout, um
// JSON por linha. Só fala o protocolo: regra de negócio (destinatário, filtro de
// grupo, "digitando", QR em PNG) fica no lado C#, em Infra/WhatsApp.
//
//	pedido:   {"id":1,"method":"groups","phone":"55..."}
//	cancelar: {"method":"cancel","id":1}
//	resposta: {"id":1,"result":...} ou {"id":1,"error":"..."}
//	evento:   {"event":"message"|"qr"|"qr_end", ...}
//
// Termina quando o stdin fecha, então não sobrevive ao processo pai.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"os/signal"
	"sync"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waE2E"
	"go.mau.fi/whatsmeow/store"
	"go.mau.fi/whatsmeow/store/sqlstore"
	"go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	waLog "go.mau.fi/whatsmeow/util/log"
	"google.golang.org/protobuf/proto"
	_ "modernc.org/sqlite"
)

type request struct {
	ID        int64  `json:"id"`
	Method    string `json:"method"`
	Phone     string `json:"phone"`
	Create    bool   `json:"create"`
	To        string `json:"to"`
	Composing bool   `json:"composing"`
	Data      []byte `json:"data"`
	Document  []byte `json:"document"`
	Caption   string `json:"caption"`
	Filename  string `json:"filename"`
	Mime      string `json:"mime"`
}

type clientState struct {
	Phone     string `json:"phone"`
	JID       string `json:"jid,omitempty"`
	Tracked   bool   `json:"tracked"`
	Connected bool   `json:"connected"`
	LoggedIn  bool   `json:"logged_in"`
}

type groupInfo struct {
	JID  string `json:"jid"`
	Name string `json:"name"`
}

type bridge struct {
	container *sqlstore.Container
	clientsMu sync.Mutex
	clients   map[string]*whatsmeow.Client

	outMu sync.Mutex
	out   *json.Encoder
}

func main() {
	if len(os.Args) != 2 {
		log.Fatal("uso: whatsapp-bridge <caminho do whatsapp.db>")
	}
	// Ctrl+C chega ao grupo de processos inteiro; quem decide a hora de parar é o
	// processo pai, fechando o stdin.
	signal.Ignore(os.Interrupt)

	// O stdout é o canal do protocolo. O logger do whatsmeow escreve em os.Stdout,
	// então ele passa a apontar para o stderr.
	out := os.Stdout
	os.Stdout = os.Stderr

	container, err := sqlstore.New(context.Background(), "sqlite", "file:"+os.Args[1]+"?_pragma=foreign_keys(1)&_pragma=busy_timeout(5000)&_pragma=journal_mode(WAL)", waLog.Stdout("Database", "WARN", true))
	if err != nil {
		log.Fatalf("failed to initialize whatsmeow sqlstore: %v", err)
	}

	b := &bridge{container: container, clients: make(map[string]*whatsmeow.Client), out: json.NewEncoder(out)}
	if err := b.serve(os.Stdin); err != nil {
		log.Fatalf("whatsapp-bridge: %v", err)
	}
}

// serve atende cada pedido na sua goroutine: um envio lento não pode segurar os
// outros números.
func (b *bridge) serve(in io.Reader) error {
	var mu sync.Mutex
	running := make(map[int64]context.CancelFunc)

	dec := json.NewDecoder(in)
	for {
		var req request
		if err := dec.Decode(&req); errors.Is(err, io.EOF) {
			return nil
		} else if err != nil {
			return fmt.Errorf("pedido inválido: %w", err)
		}

		mu.Lock()
		if req.Method == "cancel" {
			if cancel, ok := running[req.ID]; ok {
				cancel()
			}
			mu.Unlock()
			continue
		}
		ctx, cancel := context.WithCancel(context.Background())
		running[req.ID] = cancel
		mu.Unlock()

		go func() {
			result, err := b.handle(ctx, req)
			mu.Lock()
			delete(running, req.ID)
			mu.Unlock()
			cancel()
			if err != nil {
				b.write(map[string]any{"id": req.ID, "error": err.Error()})
				return
			}
			b.write(map[string]any{"id": req.ID, "result": result})
		}()
	}
}

func (b *bridge) write(v any) {
	b.outMu.Lock()
	defer b.outMu.Unlock()
	if err := b.out.Encode(v); err != nil {
		log.Fatalf("whatsapp-bridge: processo pai não lê mais: %v", err)
	}
}

func (b *bridge) handle(ctx context.Context, req request) (any, error) {
	switch req.Method {
	case "devices":
		return b.devices(ctx)
	case "disconnect":
		return nil, b.disconnect(ctx, req.Phone)
	}

	cli, err := b.ensureClient(ctx, req.Phone, req.Create)
	if err != nil {
		return nil, err
	}

	switch req.Method {
	case "ensure":
		return stateOf(req.Phone, cli), nil

	case "pair":
		return nil, b.pair(req.Phone, cli)

	case "groups":
		groups, err := cli.GetJoinedGroups(ctx)
		if err != nil {
			return nil, fmt.Errorf("failed to list joined groups: %w", err)
		}
		infos := make([]groupInfo, 0, len(groups))
		for _, g := range groups {
			infos = append(infos, groupInfo{JID: g.JID.String(), Name: g.Name})
		}
		return infos, nil

	case "is_on_whatsapp":
		results, err := cli.IsOnWhatsApp(ctx, []string{req.To})
		if err != nil {
			return nil, err
		}
		if len(results) == 0 {
			return nil, nil
		}
		res := map[string]any{"is_in": results[0].IsIn, "jid": ""}
		if !results[0].JID.IsEmpty() {
			res["jid"] = results[0].JID.String()
		}
		return res, nil

	case "chat_presence":
		jid, err := types.ParseJID(req.To)
		if err != nil {
			return nil, err
		}
		state := types.ChatPresencePaused
		if req.Composing {
			state = types.ChatPresenceComposing
		}
		return nil, cli.SendChatPresence(ctx, jid, state, types.ChatPresenceMediaText)

	// download recebe de volta o ImageMessage serializado que saiu no evento.
	case "download":
		var img waE2E.ImageMessage
		if err := proto.Unmarshal(req.Data, &img); err != nil {
			return nil, err
		}
		return cli.Download(ctx, &img)

	// upload devolve um DocumentMessage serializado, para o send_document.
	case "upload":
		up, err := cli.Upload(ctx, req.Data, whatsmeow.MediaDocument)
		if err != nil {
			return nil, err
		}
		return proto.Marshal(&waE2E.DocumentMessage{
			URL:           proto.String(up.URL),
			DirectPath:    proto.String(up.DirectPath),
			MediaKey:      up.MediaKey,
			FileEncSHA256: up.FileEncSHA256,
			FileSHA256:    up.FileSHA256,
			FileLength:    proto.Uint64(up.FileLength),
		})

	case "send_document":
		jid, err := types.ParseJID(req.To)
		if err != nil {
			return nil, err
		}
		doc := &waE2E.DocumentMessage{}
		if err := proto.Unmarshal(req.Document, doc); err != nil {
			return nil, err
		}
		doc.Mimetype = proto.String(req.Mime)
		doc.FileName = proto.String(req.Filename)
		doc.Caption = proto.String(req.Caption)
		_, err = cli.SendMessage(ctx, jid, &waE2E.Message{DocumentMessage: doc})
		return nil, err
	}
	return nil, fmt.Errorf("método desconhecido: %q", req.Method)
}

func stateOf(phone string, cli *whatsmeow.Client) clientState {
	s := clientState{Phone: phone, Tracked: true, Connected: cli.IsConnected(), LoggedIn: cli.IsLoggedIn()}
	if cli.Store.ID != nil {
		s.JID = cli.Store.ID.String()
	}
	return s
}

func (b *bridge) findDevice(ctx context.Context, phone string) (*store.Device, error) {
	devices, err := b.container.GetAllDevices(ctx)
	if err != nil {
		return nil, fmt.Errorf("failed to list devices from db: %w", err)
	}
	for _, dev := range devices {
		if dev.ID != nil && dev.ID.User == phone {
			return dev, nil
		}
	}
	return nil, nil
}

func (b *bridge) newClient(phone string, dev *store.Device) *whatsmeow.Client {
	cli := whatsmeow.NewClient(dev, waLog.Stdout("Client", "DEBUG", true))
	cli.AddEventHandler(func(evt any) { b.onEvent(phone, evt) })
	return cli
}

// ensureClient devolve o client de phone, conectado se já houver device pareado.
// create decide o que fazer quando não há: o pareamento precisa de um device em
// branco; enviar, listar grupos ou observá-los precisa de um erro claro.
func (b *bridge) ensureClient(ctx context.Context, phone string, create bool) (*whatsmeow.Client, error) {
	b.clientsMu.Lock()
	defer b.clientsMu.Unlock()

	if cli, exists := b.clients[phone]; exists {
		if cli.IsConnected() {
			return cli, nil
		}
		err := cli.Connect()
		if err == nil {
			return cli, nil
		}
		if !errors.Is(err, store.ErrDeviceDeleted) {
			return nil, fmt.Errorf("failed to connect existing whatsmeow client: %w", err)
		}
		delete(b.clients, phone)
	}

	dev, err := b.findDevice(ctx, phone)
	if err != nil {
		return nil, err
	}
	if dev == nil {
		if !create {
			return nil, fmt.Errorf("número %s não está pareado — escaneie o QR em GET /api/v1/whatsapp/qr?phone=%s", phone, phone)
		}
		dev = b.container.NewDevice()
	}

	cli := b.newClient(phone, dev)
	b.clients[phone] = cli
	if cli.Store.ID != nil {
		if err := cli.Connect(); err != nil {
			return nil, fmt.Errorf("failed to auto-connect whatsmeow client: %w", err)
		}
	}
	return cli, nil
}

// pair inicia o pareamento; os códigos saem como eventos "qr" e o fim como "qr_end".
func (b *bridge) pair(phone string, cli *whatsmeow.Client) error {
	if cli.IsLoggedIn() {
		return errors.New("already authenticated")
	}
	if cli.IsConnected() {
		cli.Disconnect()
	}

	qrChan, err := cli.GetQRChannel(context.Background())
	if err != nil {
		return fmt.Errorf("failed to get qr channel: %w", err)
	}
	go func() {
		if err := cli.Connect(); err != nil {
			log.Printf("whatsapp pairing for %s failed to connect: %v", phone, err)
		}
	}()
	go func() {
		for item := range qrChan {
			if item.Event != "code" {
				log.Printf("whatsapp pairing for %s ended with event %q: %v", phone, item.Event, item.Error)
				break
			}
			b.write(map[string]any{"event": "qr", "phone": phone, "code": item.Code})
		}
		b.write(map[string]any{"event": "qr_end", "phone": phone})
	}()
	return nil
}

// devices lista os números pareados sem conectar nenhum que não esteja rodando.
func (b *bridge) devices(ctx context.Context) ([]clientState, error) {
	devices, err := b.container.GetAllDevices(ctx)
	if err != nil {
		return nil, fmt.Errorf("failed to list devices from db: %w", err)
	}

	b.clientsMu.Lock()
	defer b.clientsMu.Unlock()
	states := make([]clientState, 0, len(devices))
	for _, dev := range devices {
		if dev.ID == nil {
			continue
		}
		s := clientState{Phone: dev.ID.User}
		if cli, tracked := b.clients[s.Phone]; tracked {
			s = stateOf(s.Phone, cli)
		}
		s.JID = dev.ID.String()
		states = append(states, s)
	}
	return states, nil
}

func (b *bridge) disconnect(ctx context.Context, phone string) error {
	b.clientsMu.Lock()
	defer b.clientsMu.Unlock()

	cli, exists := b.clients[phone]
	if !exists {
		dev, err := b.findDevice(ctx, phone)
		if err != nil || dev == nil {
			return err
		}
		cli = b.newClient(phone, dev)
	}

	if cli.Store.ID != nil {
		if err := cli.Logout(ctx); err != nil {
			cli.Disconnect()
			if delErr := cli.Store.Delete(ctx); delErr != nil {
				return fmt.Errorf("failed to force-delete device after logout error (%v): %w", err, delErr)
			}
		}
	} else if cli.IsConnected() {
		cli.Disconnect()
	}
	delete(b.clients, phone)
	return nil
}

// onEvent repassa mensagens de grupo recebidas. Roda dentro do dispatch do
// whatsmeow: nada de rede aqui, o download da imagem é um pedido à parte.
func (b *bridge) onEvent(phone string, evt any) {
	v, ok := evt.(*events.Message)
	if !ok || !v.Info.IsGroup || v.Info.IsFromMe {
		return
	}

	msg := map[string]any{
		"event": "message", "phone": phone,
		"id": v.Info.ID, "chat": v.Info.Chat.String(), "sender": v.Info.Sender.String(), "timestamp": v.Info.Timestamp,
		"conversation":     v.Message.GetConversation(),
		"image_caption":    v.Message.GetImageMessage().GetCaption(),
		"document_caption": v.Message.GetDocumentMessage().GetCaption(),
		"extended_text":    v.Message.GetExtendedTextMessage().GetText(),
	}
	if img := v.Message.GetImageMessage(); img != nil {
		raw, err := proto.Marshal(img)
		if err != nil {
			log.Printf("failed to serialize image of message %s: %v", v.Info.ID, err)
		} else {
			msg["image"], msg["image_length"], msg["image_mime"] = raw, img.GetFileLength(), img.GetMimetype()
		}
	}
	b.write(msg)
}
