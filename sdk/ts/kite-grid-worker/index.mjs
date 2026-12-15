// Zero-dependency TypeScript/JavaScript SDK for Kite Grid WASI HTTP workers (Javy / QuickJS / Node).

const B64_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

function decodeBase64(b64) {
  const clean = b64.replace(/[^A-Za-z0-9+/=]/g, "");
  const out = [];
  let buf = 0;
  let bits = 0;
  for (let i = 0; i < clean.length; i++) {
    const ch = clean[i];
    if (ch === "=") break;
    const val = B64_CHARS.indexOf(ch);
    if (val < 0) continue;
    buf = (buf << 6) | val;
    bits += 6;
    if (bits >= 8) {
      bits -= 8;
      out.push((buf >> bits) & 0xff);
    }
  }
  return new Uint8Array(out);
}

function encodeBase64(data) {
  let out = "";
  for (let i = 0; i < data.length; i += 3) {
    const b0 = data[i];
    const b1 = i + 1 < data.length ? data[i + 1] : 0;
    const b2 = i + 2 < data.length ? data[i + 2] : 0;
    const triple = (b0 << 16) | (b1 << 8) | b2;
    out += B64_CHARS[(triple >> 18) & 0x3f];
    out += B64_CHARS[(triple >> 12) & 0x3f];
    out += i + 1 < data.length ? B64_CHARS[(triple >> 6) & 0x3f] : "=";
    out += i + 2 < data.length ? B64_CHARS[triple & 0x3f] : "=";
  }
  return out;
}

function utf8Decode(bytes) {
  if (typeof TextDecoder !== "undefined") {
    return new TextDecoder("utf-8").decode(bytes);
  }
  let s = "";
  for (let i = 0; i < bytes.length; i++) s += String.fromCharCode(bytes[i]);
  return s;
}

function utf8Encode(str) {
  if (typeof TextEncoder !== "undefined") {
    return new TextEncoder().encode(str);
  }
  const arr = new Uint8Array(str.length);
  for (let i = 0; i < str.length; i++) arr[i] = str.charCodeAt(i) & 0xff;
  return arr;
}

function wrapResponse(resp) {
  resp.header = (name, value) => {
    resp.headers[name] = value;
    return resp;
  };
  return resp;
}

export function text(status, body) {
  return wrapResponse({
    status,
    headers: { "Content-Type": "text/plain; charset=utf-8" },
    bodyText: String(body ?? ""),
  });
}

export function json(status, value) {
  return wrapResponse({
    status,
    headers: { "Content-Type": "application/json; charset=utf-8" },
    bodyText: JSON.stringify(value),
  });
}

export function bytes(status, contentType, data) {
  return wrapResponse({
    status,
    headers: { "Content-Type": contentType },
    bodyBase64: encodeBase64(data),
  });
}

export function parseRequest(rawJson) {
  const obj = rawJson && rawJson.trim().length > 0 ? JSON.parse(rawJson) : {};
  const headers = obj.headers ?? {};
  const query = obj.query ?? "";
  const bodyBytes = obj.bodyBase64 ? decodeBase64(obj.bodyBase64) : new Uint8Array(0);
  return {
    method: obj.method ?? "GET",
    path: obj.path ?? "/",
    query,
    headers,
    bodyBytes,
    queryParam(name) {
      const q = query.startsWith("?") ? query.slice(1) : query;
      for (const pair of q.split("&")) {
        if (!pair) continue;
        const eq = pair.indexOf("=");
        const k = decodeURIComponent((eq >= 0 ? pair.slice(0, eq) : pair).replace(/\+/g, " "));
        if (k === name) {
          return decodeURIComponent((eq >= 0 ? pair.slice(eq + 1) : "").replace(/\+/g, " "));
        }
      }
      return null;
    },
    header(name) {
      const target = name.toLowerCase();
      for (const [k, v] of Object.entries(headers)) {
        if (k.toLowerCase() === target) return v;
      }
      return null;
    },
    bodyText() {
      return utf8Decode(bodyBytes);
    },
    json() {
      return JSON.parse(utf8Decode(bodyBytes));
    },
  };
}

export function handleRaw(rawJson, handler) {
  const req = parseRequest(rawJson);
  const resp = handler(req);
  const wire = {
    status: resp.status ?? 200,
    headers: resp.headers ?? {},
    ...(resp.bodyBase64 !== undefined ? { bodyBase64: resp.bodyBase64 } : { bodyText: resp.bodyText ?? "" }),
  };
  return JSON.stringify(wire);
}

export function run(handler) {
  // Compatible with Javy (Javy.IO.readSync/writeSync) and Node/QuickJS WASI stdin/stdout
  let input = "";
  if (typeof Javy !== "undefined" && Javy.IO) {
    const chunks = [];
    const buf = new Uint8Array(4096);
    let total = 0;
    while (true) {
      const n = Javy.IO.readSync(0, buf);
      if (n <= 0) break;
      chunks.push(buf.slice(0, n));
      total += n;
    }
    const merged = new Uint8Array(total);
    let off = 0;
    for (const c of chunks) {
      merged.set(c, off);
      off += c.length;
    }
    input = utf8Decode(merged);
    const outBytes = utf8Encode(handleRaw(input, handler));
    Javy.IO.writeSync(1, outBytes);
  }
}
