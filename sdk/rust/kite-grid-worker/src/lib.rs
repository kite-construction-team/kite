//! Zero-dependency SDK for writing Kite Grid WebAssembly HTTP edge workers.
//!
//! Reads and parses Kite's `GridHttpRequest` JSON from `stdin` (including query params,
//! case-insensitive headers, Base64 body decoding, and JSON body parsing) and writes a
//! properly escaped `GridHttpResponse` JSON envelope to `stdout`.
//!
//! # Example
//! ```no_run
//! use kite_grid_worker::{json, Request, Response};
//!
//! fn main() {
//!     kite_grid_worker::run(|req: Request| {
//!         let name = req.query_param("name").unwrap_or_else(|| "world".to_string());
//!         Response::json(200, json::object([
//!             ("greeting", json::str(format!("Hello, {name}!"))),
//!             ("method", json::str(req.method())),
//!             ("path", json::str(req.path())),
//!         ]))
//!         .header("X-Worker", "rust-sdk")
//!     });
//! }
//! ```

use std::collections::BTreeMap;
use std::fmt;
use std::io::{self, Read, Write};

/// Runs a Kite Grid WASI HTTP worker: reads the request JSON from `stdin`,
/// invokes `handler`, and writes the serialized `GridHttpResponse` JSON to `stdout`.
pub fn run<F>(handler: F)
where
    F: FnOnce(Request) -> Response,
{
    let mut input = String::new();
    let _ = io::stdin().read_to_string(&mut input);
    let output = handle_raw(&input, handler);
    let _ = io::stdout().write_all(output.as_bytes());
}

/// Pure, testable entrypoint that parses a raw `GridHttpRequest` JSON string,
/// runs `handler`, and returns the serialized `GridHttpResponse` JSON string.
pub fn handle_raw<F>(request_json: &str, handler: F) -> String
where
    F: FnOnce(Request) -> Response,
{
    let req = match Request::from_json(request_json) {
        Ok(r) => r,
        Err(err) => {
            return Response::json(
                400,
                json::object([("error", json::str(format!("Invalid Kite Grid request JSON: {err}")))]),
            )
            .to_json_string();
        }
    };
    handler(req).to_json_string()
}

/// Parsed incoming HTTP request from Kite Grid.
#[derive(Debug, Clone)]
pub struct Request {
    method: String,
    path: String,
    query: String,
    headers: BTreeMap<String, String>,
    body: Vec<u8>,
}

impl Request {
    /// Parses a Kite `GridHttpRequest` JSON payload.
    pub fn from_json(raw: &str) -> Result<Self, JsonError> {
        let trimmed = raw.trim();
        if trimmed.is_empty() {
            return Ok(Self {
                method: "GET".to_string(),
                path: "/".to_string(),
                query: String::new(),
                headers: BTreeMap::new(),
                body: Vec::new(),
            });
        }

        let root = json::parse(trimmed)?;
        let method = root
            .get("method")
            .and_then(JsonValue::as_str)
            .unwrap_or("GET")
            .to_string();
        let path = root
            .get("path")
            .and_then(JsonValue::as_str)
            .unwrap_or("/")
            .to_string();
        let query = root
            .get("query")
            .and_then(JsonValue::as_str)
            .unwrap_or("")
            .to_string();

        let mut headers = BTreeMap::new();
        if let Some(obj) = root.get("headers").and_then(JsonValue::as_object) {
            for (k, v) in obj {
                if let Some(s) = v.as_str() {
                    headers.insert(k.clone(), s.to_string());
                }
            }
        }

        let body = match root.get("bodyBase64").and_then(JsonValue::as_str) {
            Some(b64) if !b64.is_empty() => base64_decode(b64).unwrap_or_default(),
            _ => Vec::new(),
        };

        Ok(Self {
            method,
            path,
            query,
            headers,
            body,
        })
    }

    pub fn method(&self) -> &str {
        &self.method
    }

    pub fn path(&self) -> &str {
        &self.path
    }

    /// Raw query string (including leading `?` if present).
    pub fn query(&self) -> &str {
        &self.query
    }

    /// Looks up a single URL-decoded query parameter by name.
    pub fn query_param(&self, key: &str) -> Option<String> {
        let q = self.query.strip_prefix('?').unwrap_or(&self.query);
        for pair in q.split('&') {
            if pair.is_empty() {
                continue;
            }
            let (k, v) = match pair.split_once('=') {
                Some((k, v)) => (k, v),
                None => (pair, ""),
            };
            if percent_decode(k) == key {
                return Some(percent_decode(v));
            }
        }
        None
    }

    /// Case-insensitive HTTP request header lookup.
    pub fn header(&self, name: &str) -> Option<&str> {
        for (k, v) in &self.headers {
            if k.eq_ignore_ascii_case(name) {
                return Some(v.as_str());
            }
        }
        None
    }

    pub fn headers(&self) -> &BTreeMap<String, String> {
        &self.headers
    }

    pub fn body_bytes(&self) -> &[u8] {
        &self.body
    }

    pub fn body_text(&self) -> String {
        String::from_utf8_lossy(&self.body).into_owned()
    }

    /// Parses the HTTP request body as JSON.
    pub fn json(&self) -> Result<JsonValue, JsonError> {
        let s = std::str::from_utf8(&self.body)
            .map_err(|e| JsonError(format!("Request body is not valid UTF-8: {e}")))?;
        json::parse(s)
    }
}

/// Outgoing HTTP response builder for Kite Grid.
#[derive(Debug, Clone)]
pub struct Response {
    status: u16,
    headers: BTreeMap<String, String>,
    body_text: Option<String>,
    body_base64: Option<String>,
}

impl Response {
    pub fn ok(text: impl Into<String>) -> Self {
        Self::text(200, text)
    }

    pub fn text(status: u16, text: impl Into<String>) -> Self {
        let mut headers = BTreeMap::new();
        headers.insert("Content-Type".to_string(), "text/plain; charset=utf-8".to_string());
        Self {
            status,
            headers,
            body_text: Some(text.into()),
            body_base64: None,
        }
    }

    pub fn json(status: u16, value: JsonValue) -> Self {
        Self::json_raw(status, value.to_json_string())
    }

    pub fn json_raw(status: u16, raw_json: impl Into<String>) -> Self {
        let mut headers = BTreeMap::new();
        headers.insert("Content-Type".to_string(), "application/json; charset=utf-8".to_string());
        Self {
            status,
            headers,
            body_text: Some(raw_json.into()),
            body_base64: None,
        }
    }

    pub fn bytes(status: u16, content_type: impl Into<String>, data: &[u8]) -> Self {
        let mut headers = BTreeMap::new();
        headers.insert("Content-Type".to_string(), content_type.into());
        Self {
            status,
            headers,
            body_text: None,
            body_base64: Some(base64_encode(data)),
        }
    }

    pub fn empty(status: u16) -> Self {
        Self {
            status,
            headers: BTreeMap::new(),
            body_text: None,
            body_base64: None,
        }
    }

    pub fn status(mut self, code: u16) -> Self {
        self.status = code;
        self
    }

    pub fn header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.headers.insert(name.into(), value.into());
        self
    }

    /// Serializes this response into Kite Grid's `GridHttpResponse` JSON wire envelope.
    pub fn to_json_string(&self) -> String {
        let mut entries: Vec<(String, JsonValue)> = Vec::with_capacity(4);
        entries.push(("status".to_string(), JsonValue::Number(self.status as f64)));

        if !self.headers.is_empty() {
            let hdr_obj: BTreeMap<String, JsonValue> = self
                .headers
                .iter()
                .map(|(k, v)| (k.clone(), JsonValue::String(v.clone())))
                .collect();
            entries.push(("headers".to_string(), JsonValue::Object(hdr_obj)));
        }

        if let Some(ref b64) = self.body_base64 {
            entries.push(("bodyBase64".to_string(), JsonValue::String(b64.clone())));
        } else if let Some(ref text) = self.body_text {
            entries.push(("bodyText".to_string(), JsonValue::String(text.clone())));
        }

        JsonValue::Object(entries.into_iter().collect()).to_json_string()
    }
}

/// Minimal, RFC 8259 compliant JSON DOM, parser, and serializer with zero external crates.
#[derive(Debug, Clone, PartialEq)]
pub enum JsonValue {
    Null,
    Bool(bool),
    Number(f64),
    String(String),
    Array(Vec<JsonValue>),
    Object(BTreeMap<String, JsonValue>),
}

impl JsonValue {
    pub fn get(&self, key: &str) -> Option<&JsonValue> {
        match self {
            JsonValue::Object(map) => map.get(key),
            _ => None,
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            JsonValue::String(s) => Some(s.as_str()),
            _ => None,
        }
    }

    pub fn as_bool(&self) -> Option<bool> {
        match self {
            JsonValue::Bool(b) => Some(*b),
            _ => None,
        }
    }

    pub fn as_f64(&self) -> Option<f64> {
        match self {
            JsonValue::Number(n) => Some(*n),
            _ => None,
        }
    }

    pub fn as_i64(&self) -> Option<i64> {
        self.as_f64().map(|n| n as i64)
    }

    pub fn as_array(&self) -> Option<&[JsonValue]> {
        match self {
            JsonValue::Array(a) => Some(a.as_slice()),
            _ => None,
        }
    }

    pub fn as_object(&self) -> Option<&BTreeMap<String, JsonValue>> {
        match self {
            JsonValue::Object(m) => Some(m),
            _ => None,
        }
    }

    pub fn to_json_string(&self) -> String {
        let mut out = String::new();
        self.write_json(&mut out);
        out
    }

    fn write_json(&self, out: &mut String) {
        match self {
            JsonValue::Null => out.push_str("null"),
            JsonValue::Bool(b) => out.push_str(if *b { "true" } else { "false" }),
            JsonValue::Number(n) => {
                if n.is_finite() {
                    if n.fract() == 0.0 && *n >= (i64::MIN as f64) && *n <= (i64::MAX as f64) {
                        out.push_str(&(*n as i64).to_string());
                    } else {
                        out.push_str(&n.to_string());
                    }
                } else {
                    out.push_str("null");
                }
            }
            JsonValue::String(s) => write_escaped_string(s, out),
            JsonValue::Array(items) => {
                out.push('[');
                for (idx, item) in items.iter().enumerate() {
                    if idx > 0 {
                        out.push(',');
                    }
                    item.write_json(out);
                }
                out.push(']');
            }
            JsonValue::Object(map) => {
                out.push('{');
                for (idx, (k, v)) in map.iter().enumerate() {
                    if idx > 0 {
                        out.push(',');
                    }
                    write_escaped_string(k, out);
                    out.push(':');
                    v.write_json(out);
                }
                out.push('}');
            }
        }
    }
}

/// Ergonomic JSON builder & parser helpers (`json::object`, `json::array`, `json::str`, `json::num`, `json::bool`, `json::parse`).
pub mod json {
    use super::*;

    pub fn null() -> JsonValue {
        JsonValue::Null
    }

    pub fn bool(v: bool) -> JsonValue {
        JsonValue::Bool(v)
    }

    pub fn num(v: impl Into<f64>) -> JsonValue {
        JsonValue::Number(v.into())
    }

    pub fn int(v: i64) -> JsonValue {
        JsonValue::Number(v as f64)
    }

    pub fn str(v: impl Into<String>) -> JsonValue {
        JsonValue::String(v.into())
    }

    pub fn array(items: impl IntoIterator<Item = JsonValue>) -> JsonValue {
        JsonValue::Array(items.into_iter().collect())
    }

    pub fn object<K: Into<String>>(entries: impl IntoIterator<Item = (K, JsonValue)>) -> JsonValue {
        let mut map = BTreeMap::new();
        for (k, v) in entries {
            map.insert(k.into(), v);
        }
        JsonValue::Object(map)
    }

    pub fn parse(input: &str) -> Result<JsonValue, JsonError> {
        let mut parser = Parser {
            bytes: input.as_bytes(),
            pos: 0,
        };
        let value = parser.parse_value()?;
        parser.skip_ws();
        if parser.pos != parser.bytes.len() {
            return Err(JsonError(format!("Trailing characters at byte {}", parser.pos)));
        }
        Ok(value)
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JsonError(pub String);

impl fmt::Display for JsonError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for JsonError {}

struct Parser<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Parser<'a> {
    fn skip_ws(&mut self) {
        while self.pos < self.bytes.len() {
            match self.bytes[self.pos] {
                b' ' | b'\t' | b'\r' | b'\n' => self.pos += 1,
                _ => break,
            }
        }
    }

    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.pos).copied()
    }

    fn parse_value(&mut self) -> Result<JsonValue, JsonError> {
        self.skip_ws();
        match self.peek() {
            Some(b'{') => self.parse_object(),
            Some(b'[') => self.parse_array(),
            Some(b'"') => self.parse_string().map(JsonValue::String),
            Some(b't') => self.expect_literal(b"true", JsonValue::Bool(true)),
            Some(b'f') => self.expect_literal(b"false", JsonValue::Bool(false)),
            Some(b'n') => self.expect_literal(b"null", JsonValue::Null),
            Some(b'-' | b'0'..=b'9') => self.parse_number(),
            Some(c) => Err(JsonError(format!("Unexpected byte '{}' at {}", c as char, self.pos))),
            None => Err(JsonError("Unexpected end of JSON input".to_string())),
        }
    }

    fn expect_literal(&mut self, lit: &[u8], val: JsonValue) -> Result<JsonValue, JsonError> {
        if self.bytes[self.pos..].starts_with(lit) {
            self.pos += lit.len();
            Ok(val)
        } else {
            Err(JsonError(format!("Invalid literal at byte {}", self.pos)))
        }
    }

    fn parse_object(&mut self) -> Result<JsonValue, JsonError> {
        self.pos += 1; // '{'
        let mut map = BTreeMap::new();
        self.skip_ws();
        if self.peek() == Some(b'}') {
            self.pos += 1;
            return Ok(JsonValue::Object(map));
        }

        loop {
            self.skip_ws();
            if self.peek() != Some(b'"') {
                return Err(JsonError(format!("Expected string key at byte {}", self.pos)));
            }
            let key = self.parse_string()?;
            self.skip_ws();
            if self.peek() != Some(b':') {
                return Err(JsonError(format!("Expected ':' at byte {}", self.pos)));
            }
            self.pos += 1;
            let val = self.parse_value()?;
            map.insert(key, val);
            self.skip_ws();
            match self.peek() {
                Some(b',') => self.pos += 1,
                Some(b'}') => {
                    self.pos += 1;
                    return Ok(JsonValue::Object(map));
                }
                _ => return Err(JsonError(format!("Expected ',' or '}}' at byte {}", self.pos))),
            }
        }
    }

    fn parse_array(&mut self) -> Result<JsonValue, JsonError> {
        self.pos += 1; // '['
        let mut items = Vec::new();
        self.skip_ws();
        if self.peek() == Some(b']') {
            self.pos += 1;
            return Ok(JsonValue::Array(items));
        }

        loop {
            items.push(self.parse_value()?);
            self.skip_ws();
            match self.peek() {
                Some(b',') => self.pos += 1,
                Some(b']') => {
                    self.pos += 1;
                    return Ok(JsonValue::Array(items));
                }
                _ => return Err(JsonError(format!("Expected ',' or ']' at byte {}", self.pos))),
            }
        }
    }

    fn parse_string(&mut self) -> Result<String, JsonError> {
        self.pos += 1; // '"'
        let mut out = String::new();
        while self.pos < self.bytes.len() {
            let b = self.bytes[self.pos];
            self.pos += 1;
            match b {
                b'"' => return Ok(out),
                b'\\' => {
                    if self.pos >= self.bytes.len() {
                        return Err(JsonError("Unterminated escape sequence".to_string()));
                    }
                    let esc = self.bytes[self.pos];
                    self.pos += 1;
                    match esc {
                        b'"' => out.push('"'),
                        b'\\' => out.push('\\'),
                        b'/' => out.push('/'),
                        b'b' => out.push('\u{0008}'),
                        b'f' => out.push('\u{000C}'),
                        b'n' => out.push('\n'),
                        b'r' => out.push('\r'),
                        b't' => out.push('\t'),
                        b'u' => {
                            let code = self.parse_hex4()?;
                            if (0xD800..=0xDBFF).contains(&code)
                                && self.pos + 6 <= self.bytes.len()
                                && self.bytes[self.pos] == b'\\'
                                && self.bytes[self.pos + 1] == b'u'
                            {
                                self.pos += 2;
                                let low = self.parse_hex4()?;
                                if (0xDC00..=0xDFFF).contains(&low) {
                                    let combined = 0x10000
                                        + (((code as u32 - 0xD800) << 10) | (low as u32 - 0xDC00));
                                    if let Some(ch) = char::from_u32(combined) {
                                        out.push(ch);
                                    }
                                    continue;
                                }
                            }
                            if let Some(ch) = char::from_u32(code as u32) {
                                out.push(ch);
                            }
                        }
                        other => return Err(JsonError(format!("Invalid escape '\\{}'", other as char))),
                    }
                }
                _ => {
                    let start = self.pos - 1;
                    while self.pos < self.bytes.len()
                        && self.bytes[self.pos] != b'"'
                        && self.bytes[self.pos] != b'\\'
                    {
                        self.pos += 1;
                    }
                    let slice = std::str::from_utf8(&self.bytes[start..self.pos])
                        .map_err(|e| JsonError(format!("Invalid UTF-8 in string: {e}")))?;
                    out.push_str(slice);
                }
            }
        }
        Err(JsonError("Unterminated JSON string".to_string()))
    }

    fn parse_hex4(&mut self) -> Result<u16, JsonError> {
        if self.pos + 4 > self.bytes.len() {
            return Err(JsonError("Truncated \\uXXXX escape".to_string()));
        }
        let hex = std::str::from_utf8(&self.bytes[self.pos..self.pos + 4])
            .map_err(|_| JsonError("Invalid \\uXXXX escape".to_string()))?;
        self.pos += 4;
        u16::from_str_radix(hex, 16).map_err(|_| JsonError(format!("Invalid hex '{hex}'")))
    }

    fn parse_number(&mut self) -> Result<JsonValue, JsonError> {
        let start = self.pos;
        if self.peek() == Some(b'-') {
            self.pos += 1;
        }
        while matches!(self.peek(), Some(b'0'..=b'9' | b'.' | b'e' | b'E' | b'+' | b'-')) {
            self.pos += 1;
        }
        let slice = std::str::from_utf8(&self.bytes[start..self.pos])
            .map_err(|_| JsonError("Invalid number UTF-8".to_string()))?;
        let n: f64 = slice
            .parse()
            .map_err(|_| JsonError(format!("Invalid JSON number '{slice}'")))?;
        Ok(JsonValue::Number(n))
    }
}

fn write_escaped_string(s: &str, out: &mut String) {
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\u{0008}' => out.push_str("\\b"),
            '\u{000C}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                out.push_str(&format!("\\u{:04x}", c as u32));
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

fn percent_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'+' => {
                out.push(b' ');
                i += 1;
            }
            b'%' if i + 2 < bytes.len() => {
                if let (Some(hi), Some(lo)) = (hex_val(bytes[i + 1]), hex_val(bytes[i + 2])) {
                    out.push((hi << 4) | lo);
                    i += 3;
                } else {
                    out.push(bytes[i]);
                    i += 1;
                }
            }
            b => {
                out.push(b);
                i += 1;
            }
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn hex_val(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

fn base64_encode(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((triple >> 18) & 0x3F) as usize] as char);
        out.push(TABLE[((triple >> 12) & 0x3F) as usize] as char);
        out.push(if chunk.len() > 1 {
            TABLE[((triple >> 6) & 0x3F) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            TABLE[(triple & 0x3F) as usize] as char
        } else {
            '='
        });
    }
    out
}

fn base64_decode(input: &str) -> Result<Vec<u8>, JsonError> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4);
    let mut buf: u32 = 0;
    let mut bits: u8 = 0;
    for b in input.bytes() {
        let val = match b {
            b'A'..=b'Z' => b - b'A',
            b'a'..=b'z' => b - b'a' + 26,
            b'0'..=b'9' => b - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' => break,
            b' ' | b'\r' | b'\n' | b'\t' => continue,
            _ => return Err(JsonError("Invalid base64 character".to_string())),
        };
        buf = (buf << 6) | (val as u32);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push(((buf >> bits) & 0xFF) as u8);
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_request_and_builds_json_response() {
        let req_json = r#"{"method":"POST","path":"/greet","query":"?name=Kite%20Grid&n=2","headers":{"Content-Type":"application/json","X-Custom":"ok"},"bodyBase64":"eyJtc2ciOiJoZWxsbyBcIndvcmxkXCIifQ=="}"#;
        let resp_raw = handle_raw(req_json, |req| {
            assert_eq!(req.method(), "POST");
            assert_eq!(req.path(), "/greet");
            assert_eq!(req.query_param("name").as_deref(), Some("Kite Grid"));
            assert_eq!(req.header("content-type"), Some("application/json"));
            assert_eq!(req.header("x-custom"), Some("ok"));

            let body = req.json().expect("valid JSON body");
            let msg = body.get("msg").and_then(JsonValue::as_str).unwrap_or("");
            assert_eq!(msg, "hello \"world\"");

            Response::json(
                201,
                json::object([
                    ("echo", json::str(msg)),
                    ("ok", json::bool(true)),
                    ("count", json::int(2)),
                ]),
            )
            .header("X-Worker", "rust-sdk")
        });

        let parsed = json::parse(&resp_raw).expect("valid GridHttpResponse JSON");
        assert_eq!(parsed.get("status").and_then(JsonValue::as_i64), Some(201));
        assert_eq!(
            parsed
                .get("headers")
                .and_then(|h| h.get("X-Worker"))
                .and_then(JsonValue::as_str),
            Some("rust-sdk")
        );
        let body_text = parsed.get("bodyText").and_then(JsonValue::as_str).unwrap();
        let inner = json::parse(body_text).expect("valid inner JSON");
        assert_eq!(inner.get("echo").and_then(JsonValue::as_str), Some("hello \"world\""));
        assert_eq!(inner.get("ok").and_then(JsonValue::as_bool), Some(true));
        assert_eq!(inner.get("count").and_then(JsonValue::as_i64), Some(2));
    }

    #[test]
    fn encodes_binary_response_base64() {
        let resp = Response::bytes(200, "application/octet-stream", &[0x00, 0x61, 0x73, 0x6D]);
        let parsed = json::parse(&resp.to_json_string()).unwrap();
        let b64 = parsed.get("bodyBase64").and_then(JsonValue::as_str).unwrap();
        assert_eq!(base64_decode(b64).unwrap(), vec![0x00, 0x61, 0x73, 0x6D]);
    }
}
