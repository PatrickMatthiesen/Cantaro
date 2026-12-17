import { z } from 'zod';

const notificationSchema = z.object({ mediaTitleId: z.string().min(1).optional() });
export type MediaProgressUpdateNotification = z.infer<typeof notificationSchema>;

function parseFrame(event: string, data: string[]): MediaProgressUpdateNotification | null {
  if (!['', 'message', 'library-changed'].includes(event) || data.length === 0) return null;
  try {
    const parsed = notificationSchema.safeParse(JSON.parse(data.join('\n')));
    return parsed.success ? parsed.data : null;
  } catch {
    return null;
  }
}

function createFrameParser(
  onFrame: (event: string, data: string[]) => void,
  maxFrameLength: number,
) {
  let length = 0;
  let data: string[] = [];
  let event = '';
  const checkLength = (pending: number) => {
    if (length + pending > maxFrameLength) throw new Error('Oversized event frame');
  };

  return {
    checkLength,
    parseLine(rawLine: string) {
      checkLength(rawLine.length + 1);
      length += rawLine.length + 1;
      const line = rawLine.replace(/\r$/, '');
      if (line === '') {
        if (data.length) onFrame(event, data);
        data = [];
        event = '';
        length = 0;
      } else if (line.startsWith('data:')) {
        data.push(line.slice(5).replace(/^ /, ''));
      } else if (line.startsWith('event:')) {
        event = line.slice(6).trim();
      }
    },
  };
}

function consumeCompleteLines(
  buffer: string,
  parser: ReturnType<typeof createFrameParser>,
  signal?: AbortSignal,
) {
  if (signal?.aborted) return '';
  let start = 0;
  for (let end = buffer.indexOf('\n'); end !== -1; end = buffer.indexOf('\n', start)) {
    if (signal?.aborted) break;
    parser.parseLine(buffer.slice(start, end));
    start = end + 1;
  }
  const pending = buffer.slice(start);
  parser.checkLength(pending.length);
  return pending;
}

function attachReaderCancellation(reader: ReadableStreamDefaultReader<Uint8Array>, signal?: AbortSignal) {
  const cancel = () => reader.cancel().catch(() => undefined);
  const onAbort = () => { void cancel(); };
  signal?.addEventListener('abort', onAbort, { once: true });

  return async () => {
    signal?.removeEventListener('abort', onAbort);
    await cancel();
    reader.releaseLock();
  };
}

/** Reads SSE frames from a ReadableStream body, invoking onFrame on blank-line boundaries. */
export async function readSseFrames(
  body: ReadableStream<Uint8Array>,
  onFrame: (event: string, data: string[]) => void,
  maxFrameLength = 16_384,
  signal?: AbortSignal,
): Promise<void> {
  const reader = body.getReader();
  const disposeReader = attachReaderCancellation(reader, signal);
  const decoder = new TextDecoder();
  let buffer = '';
  const parser = createFrameParser(onFrame, maxFrameLength);
  try {
    while (true) {
      if (signal?.aborted) return;
      const { value, done } = await reader.read();
      if (done) return;
      buffer = consumeCompleteLines(buffer + decoder.decode(value, { stream: true }), parser, signal);
    }
  } finally {
    await disposeReader();
  }
}

/** Reads small invalidation frames; library state always comes from the API. */
export async function readLibraryEvents(
  body: ReadableStream<Uint8Array>,
  listener: (notification: MediaProgressUpdateNotification) => void,
  signal?: AbortSignal,
): Promise<void> {
  await readSseFrames(body, (event, data) => {
    const notification = parseFrame(event, data);
    if (notification) listener(notification);
  }, 16_384, signal);
}
