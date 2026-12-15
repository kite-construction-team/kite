// Package kitegrid provides a zero-dependency SDK for writing Kite Grid
// WebAssembly HTTP edge workers targeting Go/TinyGo WASI (`GOOS=wasip1 GOARCH=wasm`).
package kitegrid

import (
	"encoding/base64"
	"encoding/json"
	"io"
	"net/url"
	"os"
	"strings"
)

// Request is the parsed incoming HTTP request passed by Kite Grid over WASI stdin.
type Request struct {
	Method     string            `json:"method"`
	Path       string            `json:"path"`
	Query      string            `json:"query"`
	Headers    map[string]string `json:"headers"`
	BodyBase64 string            `json:"bodyBase64"`

	decodedBody []byte
	parsedQuery url.Values
}

// Header returns a request header value using case-insensitive lookup.
func (r *Request) Header(name string) string {
	for k, v := range r.Headers {
		if strings.EqualFold(k, name) {
			return v
		}
	}
	return ""
}

// QueryParam returns a URL-decoded query parameter value by key.
func (r *Request) QueryParam(key string) string {
	if r.parsedQuery == nil {
		raw := strings.TrimPrefix(r.Query, "?")
		vals, _ := url.ParseQuery(raw)
		r.parsedQuery = vals
	}
	return r.parsedQuery.Get(key)
}

// BodyBytes returns the raw decoded request body bytes.
func (r *Request) BodyBytes() []byte {
	return r.decodedBody
}

// BodyText returns the request body as a UTF-8 string.
func (r *Request) BodyText() string {
	return string(r.decodedBody)
}

// DecodeJSON unmarshals the request body into dst.
func (r *Request) DecodeJSON(dst any) error {
	return json.Unmarshal(r.decodedBody, dst)
}

// Response is the outgoing HTTP response written by a Kite Grid Wasm worker.
type Response struct {
	Status     int               `json:"status"`
	Headers    map[string]string `json:"headers,omitempty"`
	BodyText   string            `json:"bodyText,omitempty"`
	BodyBase64 string            `json:"bodyBase64,omitempty"`
}

// WithHeader sets a response header and returns the updated Response.
func (r Response) WithHeader(name, value string) Response {
	if r.Headers == nil {
		r.Headers = make(map[string]string)
	}
	r.Headers[name] = value
	return r
}

// Text builds a plain-text UTF-8 response.
func Text(status int, body string) Response {
	return Response{
		Status:   status,
		Headers:  map[string]string{"Content-Type": "text/plain; charset=utf-8"},
		BodyText: body,
	}
}

// JSON marshals v to JSON and builds an application/json response.
func JSON(status int, v any) Response {
	raw, err := json.Marshal(v)
	if err != nil {
		return Text(500, "JSON marshal error: "+err.Error())
	}
	return Response{
		Status:   status,
		Headers:  map[string]string{"Content-Type": "application/json; charset=utf-8"},
		BodyText: string(raw),
	}
}

// Bytes builds a binary response automatically encoded as bodyBase64.
func Bytes(status int, contentType string, data []byte) Response {
	return Response{
		Status:     status,
		Headers:    map[string]string{"Content-Type": contentType},
		BodyBase64: base64.StdEncoding.EncodeToString(data),
	}
}

// Run reads the GridHttpRequest JSON from stdin, invokes handler, and writes
// the GridHttpResponse JSON envelope to stdout.
func Run(handler func(req *Request) Response) {
	rawIn, _ := io.ReadAll(os.Stdin)
	req := &Request{Method: "GET", Path: "/", Headers: map[string]string{}}
	if len(strings.TrimSpace(string(rawIn))) > 0 {
		if err := json.Unmarshal(rawIn, req); err != nil {
			_ = json.NewEncoder(os.Stdout).Encode(JSON(400, map[string]any{"error": err.Error()}))
			return
		}
	}
	if req.BodyBase64 != "" {
		if decoded, err := base64.StdEncoding.DecodeString(req.BodyBase64); err == nil {
			req.decodedBody = decoded
		}
	}

	resp := handler(req)
	if resp.Status == 0 {
		resp.Status = 200
	}
	_ = json.NewEncoder(os.Stdout).Encode(resp)
}
