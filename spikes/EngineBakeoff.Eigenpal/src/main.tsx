import React, { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { blankDocumentBytes } from '@docx-editor.dev/core';
import { DocxEditor } from '@docx-editor.dev/react';
import '@docx-editor.dev/core/styles/editor.css';

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (msg: unknown) => void;
        addEventListener: (type: string, listener: (ev: { data: unknown }) => void) => void;
      };
    };
    DocxBridge?: {
      loadBase64: (b64: string, name?: string) => void;
      getStatus: () => { ready: boolean; fileName: string; byteLength: number };
    };
  }
}

function base64ToUint8Array(b64: string): Uint8Array {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

function App() {
  const [docBytes, setDocBytes] = useState<Uint8Array>(() => blankDocumentBytes());
  const [fileName, setFileName] = useState<string>('Untitled.docx');
  const [docKey, setDocKey] = useState<number>(1);
  const statusRef = useRef({ ready: false, fileName: 'Untitled.docx', byteLength: 0 });

  useEffect(() => {
    statusRef.current = { ready: true, fileName, byteLength: docBytes.byteLength };
    window.DocxBridge = {
      loadBase64: (b64: string, name = 'Document.docx') => {
        const bytes = base64ToUint8Array(b64);
        setFileName(name);
        setDocBytes(bytes);
        setDocKey((k) => k + 1);
      },
      getStatus: () => statusRef.current,
    };

    window.chrome?.webview?.postMessage({
      type: 'editor-ready',
      fileName,
      byteLength: docBytes.byteLength,
      online: navigator.onLine,
    });
  }, [docBytes, fileName]);

  return (
    <div style={{ width: '100%', height: '100%', display: 'flex', flexDirection: 'column' }}>
      <DocxEditor
        key={docKey}
        document={docBytes}
        style={{ flex: 1, minHeight: 0 }}
      />
    </div>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
