/** LanCamera Publisher API v1. The caller owns all source tracks. */
export type PublisherState = "connecting" | "approval" | "sending" | "stopped" | "error";
export interface PublisherProgress {
  stage: "starting" | "sending" | "confirmed" | "waiting" | "unconfirmed";
  /** Seconds waiting for a send or receipt, otherwise zero. */
  seconds: number;
  /** Current session only. Decoding at the receiver does not imply use in a meeting. */
  input: number;
  sent: number;
  decoded: number;
}
export interface PublishOptions {
  receiver: string | URL;
  source: HTMLCanvasElement | HTMLVideoElement | MediaStream;
  name?: string;
  /** Requested upper limit. Integer from 1 through 30, default 30. */
  fps?: number;
  onState?: (event: { state: PublisherState; reason: string }) => void;
  onProgress?: (progress: PublisherProgress) => void;
}
export interface PublisherSession { readonly stop: () => void }
export function publish(options: PublishOptions): PublisherSession;
