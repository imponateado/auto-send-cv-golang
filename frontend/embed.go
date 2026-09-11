// Package frontend embute o cliente web estático no binário do Go.
package frontend

import "embed"

//go:embed index.html styles.css app.js
var FS embed.FS
