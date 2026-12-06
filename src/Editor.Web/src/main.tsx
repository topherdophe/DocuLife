import { useCallback, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import {
  blankDocumentBytes,
  type Editor,
  type TextMatch,
} from '@docx-editor.dev/core';
import { exportMarkdown } from '@docx-editor.dev/docx-to-markdown';
import { DocxEditor, type DocxEditorRef } from '@docx-editor.dev/react';
import '@docx-editor.dev/core/styles/editor.css';
import './styles.css';

type ColorMode = 'light' | 'dark' | 'system';

interface BridgeMessage {
  type: string;
  requestId?: string;
  payload?: Record<string, unknown>;
}

interface MetricsPayload {
  pageCount: number;
  currentPage: number;
  zoom: number;
  wordCount: number;
}

interface DocuLifeBridgeApi {
  dispatch: (command: string, payload?: unknown) => void;
  setTheme: (colorMode: ColorMode) => void;
  setReadOnly: (readOnly: boolean) => void;
  setZoom: (zoomPercent: number) => void;
  setZoomModeAuto: () => void;
  undo: () => void;
  redo: () => void;
  focus: () => void;
  prepareForPrint: () => void;
  restoreAfterPrint: () => void;
  markClean: () => void;
}

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (msg: unknown) => void;
        addEventListener: (type: string, listener: (ev: { data: unknown }) => void) => void;
        removeEventListener?: (type: string, listener: (ev: { data: unknown }) => void) => void;
      };
    };
    DocuLifeBridge?: DocuLifeBridgeApi;
  }
}

function postToHost(message: Record<string, unknown>): void {
  window.chrome?.webview?.postMessage(message);
}

function base64ToUint8Array(b64: string): Uint8Array {
  if (!b64) {
    return blankDocumentBytes();
  }
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) {
    out[i] = bin.charCodeAt(i);
  }
  return out;
}

function arrayBufferToBase64(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  const chunkSize = 0x8000;
  const chunks: string[] = [];
  for (let i = 0; i < bytes.length; i += chunkSize) {
    const slice = bytes.subarray(i, Math.min(i + chunkSize, bytes.length));
    chunks.push(String.fromCharCode(...slice));
  }
  return btoa(chunks.join(''));
}

const paragraphWordCache = new WeakMap<object, number>();

function countWordsInText(text: string): number {
  const trimmed = text.trim();
  if (!trimmed) {
    return 0;
  }
  let count = 0;
  let inWord = false;
  for (let i = 0; i < trimmed.length; i++) {
    const code = trimmed.charCodeAt(i);
    const isSpace =
      code === 32 ||
      code === 9 ||
      code === 10 ||
      code === 13 ||
      code === 160;
    if (isSpace) {
      inWord = false;
    } else if (!inWord) {
      inWord = true;
      count++;
    }
  }
  return count;
}

function countEditorWords(editor: Editor): number {
  const paragraphs = editor.getParagraphs();
  let total = 0;
  for (const p of paragraphs) {
    const cached = paragraphWordCache.get(p);
    if (cached !== undefined) {
      total += cached;
    } else {
      const words = countWordsInText(p.acceptedText ?? '');
      paragraphWordCache.set(p, words);
      total += words;
    }
  }
  return total;
}

function readMetrics(editor: Editor): MetricsPayload {
  const pageCount = Math.max(1, editor.getTotalPages());
  const currentPage = Math.max(1, Math.min(pageCount, editor.getCurrentPage()));
  const zoom = Math.round(editor.getZoom() * 1000) / 10;
  const wordCount = countEditorWords(editor);
  return { pageCount, currentPage, zoom, wordCount };
}

function hasOpenPopupOrDialog(): boolean {
  const selectors = [
    '[role="dialog"]',
    '[role="alertdialog"]',
    '[role="menu"]',
    '[role="listbox"]',
    '.docx-dialog-overlay',
    '.docx-dialog',
    '.docx-menubar__menu',
    '.docx-contextmenu',
    '.docx-nav--open',
    '[data-state="open"]',
  ];
  for (const selector of selectors) {
    const elements = document.querySelectorAll(selector);
    for (const el of elements) {
      if (el instanceof HTMLElement) {
        const style = window.getComputedStyle(el);
        if (style.display !== 'none' && style.visibility !== 'hidden') {
          return true;
        }
      } else {
        return true;
      }
    }
  }
  return false;
}

function mapHostShortcut(
  e: KeyboardEvent,
): { key: string; ctrl: boolean; shift: boolean; alt: boolean } | null {
  if (e.key === 'F11' && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey) {
    return { key: 'F11', ctrl: false, shift: false, alt: false };
  }

  if (e.key === 'Escape' && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey) {
    if (hasOpenPopupOrDialog()) {
      return null;
    }
    return { key: 'Escape', ctrl: false, shift: false, alt: false };
  }

  if (!e.ctrlKey || e.altKey || e.metaKey) {
    return null;
  }

  const lower = e.key.toLowerCase();
  const shift = e.shiftKey;

  if (!shift && lower === 'n') return { key: 'N', ctrl: true, shift: false, alt: false };
  if (!shift && lower === 'o') return { key: 'O', ctrl: true, shift: false, alt: false };
  if (lower === 's') return { key: 'S', ctrl: true, shift, alt: false };
  if (!shift && lower === 'w') return { key: 'W', ctrl: true, shift: false, alt: false };
  if (lower === 'f') return { key: 'F', ctrl: true, shift, alt: false };
  if (!shift && lower === 'h') return { key: 'H', ctrl: true, shift: false, alt: false };
  if (!shift && lower === 'p') return { key: 'P', ctrl: true, shift: false, alt: false };
  if (!shift && (e.key === '\\' || e.code === 'Backslash')) {
    return { key: '\\', ctrl: true, shift: false, alt: false };
  }
  if (shift && lower === 'm') return { key: 'M', ctrl: true, shift: true, alt: false };
  if (e.key === '+' || e.key === '=' || e.code === 'Equal' || e.code === 'NumpadAdd') {
    return { key: '+', ctrl: true, shift: false, alt: false };
  }
  if (e.key === '-' || e.key === '_' || e.code === 'Minus' || e.code === 'NumpadSubtract') {
    return { key: '-', ctrl: true, shift: false, alt: false };
  }
  if (!shift && (e.key === '0' || e.code === 'Digit0' || e.code === 'Numpad0')) {
    return { key: '0', ctrl: true, shift: false, alt: false };
  }

  return null;
}

async function waitForOpenSettled(editor: Editor): Promise<void> {
  const deadline = performance.now() + 5000;
  while (editor.snapshot().isOpening && performance.now() < deadline) {
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
  }
  await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
}

function App() {
  const docxRef = useRef<DocxEditorRef | null>(null);
  const editorRef = useRef<Editor | null>(null);
  const readyPostedRef = useRef(false);
  const cleanRevisionRef = useRef<number>(0);
  const isDirtyRef = useRef<boolean>(false);
  const isLoadingRef = useRef<boolean>(false);
  const lastMetricsRef = useRef<MetricsPayload | null>(null);
  const lastMatchesRef = useRef<readonly TextMatch[]>([]);
  const prePrintZoomRef = useRef<{ wasAuto: boolean; zoom: number } | null>(null);
  const pendingMessagesRef = useRef<BridgeMessage[]>([]);

  const [colorMode, setColorMode] = useState<ColorMode>('system');
  const [readOnly, setReadOnly] = useState<boolean>(false);
  const [title, setTitle] = useState<string>('Untitled.docx');

  const emitMetricsIfChanged = useCallback((editor: Editor, force = false) => {
    const next = readMetrics(editor);
    const prev = lastMetricsRef.current;
    if (
      force ||
      !prev ||
      prev.pageCount !== next.pageCount ||
      prev.currentPage !== next.currentPage ||
      prev.zoom !== next.zoom ||
      prev.wordCount !== next.wordCount
    ) {
      lastMetricsRef.current = next;
      postToHost({
        type: 'metrics-changed',
        pageCount: next.pageCount,
        currentPage: next.currentPage,
        zoom: next.zoom,
        wordCount: next.wordCount,
      });
    }
  }, []);

  const dispatchSync = useCallback(
    (command: string, rawPayload?: unknown) => {
      const payload =
        rawPayload && typeof rawPayload === 'object'
          ? (rawPayload as Record<string, unknown>)
          : undefined;
      const editor = editorRef.current;

      switch (command) {
        case 'setTheme': {
          const modeVal =
            typeof rawPayload === 'string'
              ? rawPayload
              : typeof payload?.colorMode === 'string'
                ? payload.colorMode
                : 'system';
          const normalized: ColorMode =
            modeVal === 'light' || modeVal === 'dark' ? modeVal : 'system';
          setColorMode(normalized);
          break;
        }
        case 'setReadOnly': {
          const flag =
            typeof rawPayload === 'boolean'
              ? rawPayload
              : Boolean(payload?.readOnly);
          setReadOnly(flag);
          editor?.setEditingMode(flag ? 'viewing' : 'editing');
          break;
        }
        case 'setZoom': {
          if (!editor) break;
          const rawZoom =
            typeof rawPayload === 'number'
              ? rawPayload
              : typeof payload?.zoomPercent === 'number'
                ? payload.zoomPercent
                : typeof payload?.zoom === 'number'
                  ? payload.zoom
                  : 100;
          const scale = rawZoom > 10 ? rawZoom / 100 : rawZoom;
          editor.setZoom(scale);
          emitMetricsIfChanged(editor);
          break;
        }
        case 'setZoomModeAuto': {
          if (!editor) break;
          editor.setZoomMode('auto');
          emitMetricsIfChanged(editor);
          break;
        }
        case 'undo': {
          if (editor && editor.can({ type: 'undo' }).ok) {
            editor.exec({ type: 'undo' });
          }
          break;
        }
        case 'redo': {
          if (editor && editor.can({ type: 'redo' }).ok) {
            editor.exec({ type: 'redo' });
          }
          break;
        }
        case 'focus': {
          editor?.focus();
          break;
        }
        case 'prepareForPrint': {
          if (editor && !prePrintZoomRef.current) {
            const mode = editor.getZoomMode();
            const isAuto =
              typeof mode === 'object' && mode !== null && mode.type !== 'fixed';
            prePrintZoomRef.current = {
              wasAuto: isAuto,
              zoom: editor.getZoom(),
            };
            if (Math.abs(editor.getZoom() - 1) > 0.001) {
              editor.setZoom(1);
            }
          }
          document.body.classList.add('doculife-printing');
          break;
        }
        case 'restoreAfterPrint': {
          document.body.classList.remove('doculife-printing');
          if (editor && prePrintZoomRef.current) {
            const prev = prePrintZoomRef.current;
            prePrintZoomRef.current = null;
            if (prev.wasAuto) {
              editor.setZoomMode('auto');
            } else {
              editor.setZoom(prev.zoom);
            }
            emitMetricsIfChanged(editor);
          }
          break;
        }
        case 'markClean': {
          if (editor) {
            cleanRevisionRef.current = editor.getDocumentHandle().revision;
          }
          isDirtyRef.current = false;
          break;
        }
        default:
          break;
      }
    },
    [emitMetricsIfChanged],
  );

  const handleAsyncRequest = useCallback(
    async (msg: BridgeMessage) => {
      const editor = editorRef.current;
      const requestId = msg.requestId ?? '';
      const resultType = `${msg.type.replace(/-request$/, '')}-result`;

      if (!editor) {
        pendingMessagesRef.current.push(msg);
        return;
      }

      const replyOk = (data: Record<string, unknown>) => {
        postToHost({
          type: resultType,
          requestId,
          ok: true,
          data,
          error: null,
        });
      };

      const replyErr = (err: unknown) => {
        const message = err instanceof Error ? err.message : String(err);
        postToHost({
          type: resultType,
          requestId,
          ok: false,
          data: null,
          error: message,
        });
      };

      const payload = msg.payload ?? {};

      try {
        switch (msg.type) {
          case 'load-request': {
            const base64 = typeof payload.base64 === 'string' ? payload.base64 : '';
            const fileName =
              typeof payload.fileName === 'string' && payload.fileName.length > 0
                ? payload.fileName
                : 'Untitled.docx';
            const nextReadOnly = Boolean(payload.readOnly);

            isLoadingRef.current = true;
            try {
              const bytes = base64ToUint8Array(base64);
              setTitle(fileName);
              setReadOnly(nextReadOnly);
              lastMatchesRef.current = [];
              editor.load(bytes);
              await waitForOpenSettled(editor);

              const snap = editor.snapshot();
              if (snap.openFailure || snap.parseError) {
                const code = snap.openFailure?.code ?? 'open-failed';
                const message =
                  snap.parseError ??
                  snap.openFailure?.reason ??
                  'Failed to open document.';
                postToHost({ type: 'open-failure', code, message });
                replyErr(message);
                return;
              }

              editor.setEditingMode(nextReadOnly ? 'viewing' : 'editing');
              cleanRevisionRef.current = editor.getDocumentHandle().revision;
              isDirtyRef.current = false;

              const metrics = readMetrics(editor);
              lastMetricsRef.current = metrics;
              postToHost({
                type: 'metrics-changed',
                pageCount: metrics.pageCount,
                currentPage: metrics.currentPage,
                zoom: metrics.zoom,
                wordCount: metrics.wordCount,
              });
              replyOk({ ...metrics });
            } finally {
              isLoadingRef.current = false;
            }
            break;
          }
          case 'save-request': {
            const buf = await editor.save();
            const base64 = arrayBufferToBase64(buf);
            replyOk({ base64 });
            break;
          }
          case 'find-request': {
            const query = typeof payload.query === 'string' ? payload.query : '';
            const matchCase = Boolean(payload.matchCase);
            const wholeWord = Boolean(payload.wholeWord);
            if (!query) {
              lastMatchesRef.current = [];
              replyOk({ matchCount: 0, activeIndex: -1 });
              break;
            }
            const matches = editor.findMatches(query, { matchCase, wholeWord });
            lastMatchesRef.current = matches;
            let activeIndex = -1;
            if (matches.length > 0) {
              editor.selectMatch(matches[0]);
              activeIndex = 0;
            }
            replyOk({ matchCount: matches.length, activeIndex });
            break;
          }
          case 'navigate-match-request': {
            const matches = lastMatchesRef.current;
            if (matches.length === 0) {
              replyOk({ activeIndex: -1 });
              break;
            }
            const requested =
              typeof payload.index === 'number' ? Math.trunc(payload.index) : 0;
            const normalized =
              ((requested % matches.length) + matches.length) % matches.length;
            editor.selectMatch(matches[normalized]);
            replyOk({ activeIndex: normalized });
            break;
          }
          case 'replace-current-request': {
            const findText =
              typeof payload.findText === 'string' ? payload.findText : '';
            const replaceText =
              typeof payload.replaceText === 'string' ? payload.replaceText : '';
            const matchIndex =
              typeof payload.matchIndex === 'number'
                ? Math.trunc(payload.matchIndex)
                : 0;
            const matchCase = Boolean(payload.matchCase);
            const wholeWord = Boolean(payload.wholeWord);

            if (!findText) {
              lastMatchesRef.current = [];
              replyOk({ matchCount: 0, activeIndex: -1 });
              break;
            }

            const matches = editor.findMatches(findText, {
              matchCase,
              wholeWord,
            });
            if (matches.length === 0) {
              lastMatchesRef.current = [];
              replyOk({ matchCount: 0, activeIndex: -1 });
              break;
            }

            const targetIndex = Math.max(
              0,
              Math.min(matchIndex, matches.length - 1),
            );
            editor.exec({
              type: 'replaceMatch',
              match: matches[targetIndex],
              text: replaceText,
            });

            const remaining = editor.findMatches(findText, {
              matchCase,
              wholeWord,
            });
            lastMatchesRef.current = remaining;

            let activeIndex = -1;
            if (remaining.length > 0) {
              activeIndex = Math.min(targetIndex, remaining.length - 1);
              editor.selectMatch(remaining[activeIndex]);
            }
            replyOk({ matchCount: remaining.length, activeIndex });
            break;
          }
          case 'replace-all-request': {
            const findText =
              typeof payload.findText === 'string' ? payload.findText : '';
            const replaceText =
              typeof payload.replaceText === 'string' ? payload.replaceText : '';
            const matchCase = Boolean(payload.matchCase);
            const wholeWord = Boolean(payload.wholeWord);

            if (!findText) {
              replyOk({ replacedCount: 0 });
              break;
            }

            const execResult = editor.exec({
              type: 'replaceAllMatches',
              query: findText,
              text: replaceText,
              matchCase,
              wholeWord,
            });
            lastMatchesRef.current = [];
            const replacedCount = execResult.ok
              ? (execResult.replacements?.replaced ?? 0)
              : 0;
            replyOk({ replacedCount });
            break;
          }
          case 'get-metrics-request': {
            const metrics = readMetrics(editor);
            lastMetricsRef.current = metrics;
            replyOk({ ...metrics });
            break;
          }
          case 'extract-text-request': {
            const text = editor
              .getParagraphs()
              .map((p) => p.acceptedText ?? '')
              .join('\n');
            replyOk({ text });
            break;
          }
          case 'extract-markdown-request': {
            const buf = await editor.save();
            const md = await exportMarkdown(new Uint8Array(buf));
            replyOk({ markdown: md.markdown });
            break;
          }
          default:
            replyErr(`Unknown request type: ${msg.type}`);
            break;
        }
      } catch (err) {
        replyErr(err);
      }
    },
    [],
  );

  useEffect(() => {
    window.DocuLifeBridge = {
      dispatch: dispatchSync,
      setTheme: (mode) => dispatchSync('setTheme', { colorMode: mode }),
      setReadOnly: (ro) => dispatchSync('setReadOnly', { readOnly: ro }),
      setZoom: (zoomPercent) => dispatchSync('setZoom', { zoomPercent }),
      setZoomModeAuto: () => dispatchSync('setZoomModeAuto'),
      undo: () => dispatchSync('undo'),
      redo: () => dispatchSync('redo'),
      focus: () => dispatchSync('focus'),
      prepareForPrint: () => dispatchSync('prepareForPrint'),
      restoreAfterPrint: () => dispatchSync('restoreAfterPrint'),
      markClean: () => dispatchSync('markClean'),
    };
  }, [dispatchSync]);

  useEffect(() => {
    const webview = window.chrome?.webview;
    if (!webview) {
      return;
    }

    const listener = (ev: { data: unknown }) => {
      let msg: BridgeMessage | null = null;
      if (typeof ev.data === 'string') {
        try {
          msg = JSON.parse(ev.data) as BridgeMessage;
        } catch {
          return;
        }
      } else if (ev.data && typeof ev.data === 'object') {
        msg = ev.data as BridgeMessage;
      }
      if (!msg || typeof msg.type !== 'string') {
        return;
      }
      void handleAsyncRequest(msg);
    };

    webview.addEventListener('message', listener);
    return () => {
      webview.removeEventListener?.('message', listener);
    };
  }, [handleAsyncRequest]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const mapped = mapHostShortcut(e);
      if (!mapped) {
        return;
      }
      e.preventDefault();
      e.stopPropagation();
      postToHost({
        type: 'shortcut-pressed',
        key: mapped.key,
        ctrl: mapped.ctrl,
        shift: mapped.shift,
        alt: mapped.alt,
      });
    };

    window.addEventListener('keydown', onKeyDown, true);
    return () => {
      window.removeEventListener('keydown', onKeyDown, true);
    };
  }, []);

  const handleReady = useCallback(
    (editor: Editor) => {
      editorRef.current = editor;
      cleanRevisionRef.current = editor.getDocumentHandle().revision;

      editor.on('change', (change) => {
        if (!isLoadingRef.current && change.source === undefined) {
          if (change.revision !== cleanRevisionRef.current) {
            isDirtyRef.current = true;
            postToHost({
              type: 'dirty-changed',
              isDirty: true,
              revision: change.revision,
            });
          }
        }
        emitMetricsIfChanged(editor);
      });

      editor.on('selectionChange', (snapshot) => {
        if (snapshot.openFailure) {
          postToHost({
            type: 'open-failure',
            code: snapshot.openFailure.code,
            message: snapshot.openFailure.reason,
          });
        }
        emitMetricsIfChanged(editor);
      });

      if (!readyPostedRef.current) {
        readyPostedRef.current = true;
        const metrics = readMetrics(editor);
        lastMetricsRef.current = metrics;
        postToHost({
          type: 'editor-ready',
          pageCount: metrics.pageCount,
          zoom: metrics.zoom,
        });
      }

      if (pendingMessagesRef.current.length > 0) {
        const queued = pendingMessagesRef.current.splice(0);
        for (const msg of queued) {
          void handleAsyncRequest(msg);
        }
      }
    },
    [emitMetricsIfChanged, handleAsyncRequest],
  );

  return (
    <div className="doculife-editor-root">
      <DocxEditor
        ref={docxRef}
        document="blank"
        title={title}
        mode={readOnly ? 'view' : 'edit'}
        colorMode={colorMode}
        navigation={{ findShortcut: false }}
        onReady={handleReady}
        onSave={() =>
          postToHost({
            type: 'shortcut-pressed',
            key: 'S',
            ctrl: true,
            shift: false,
            alt: false,
          })
        }
        onOpen={() =>
          postToHost({
            type: 'shortcut-pressed',
            key: 'O',
            ctrl: true,
            shift: false,
            alt: false,
          })
        }
      />
    </div>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
