export interface GridRequest {
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly headers: Record<string, string>;
  readonly bodyBytes: Uint8Array;
  queryParam(name: string): string | null;
  header(name: string): string | null;
  bodyText(): string;
  json<T = unknown>(): T;
}

export interface GridResponse {
  status: number;
  headers: Record<string, string>;
  bodyText?: string;
  bodyBase64?: string;
  header(name: string, value: string): GridResponse;
}

export function text(status: number, body: string): GridResponse;
export function json(status: number, value: unknown): GridResponse;
export function bytes(status: number, contentType: string, data: Uint8Array): GridResponse;
export function parseRequest(rawJson: string): GridRequest;
export function handleRaw(rawJson: string, handler: (req: GridRequest) => GridResponse): string;
export function run(handler: (req: GridRequest) => GridResponse): void;
