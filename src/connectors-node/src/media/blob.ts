/**
 * Wraps media bytes in a Blob for a multipart upload. Media buffers (S3, sharp, ffmpeg) are never
 * SharedArrayBuffer-backed, so the cast only satisfies BlobPart's typing and avoids copying the bytes.
 */
export function mediaBlob(bytes: Buffer, type: string): Blob {
  return new Blob([bytes as Uint8Array<ArrayBuffer>], { type });
}
