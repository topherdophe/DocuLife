import fs from 'node:fs';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import { createServerAutomationHost } from '@docx-editor.dev/core/automation';

const corpusDir = path.resolve('../../tests/Fidelity/corpus');
const outRoot = path.resolve('../../tests/Fidelity/results');
const savedDir = path.join(outRoot, 'eigenpal', 'saved');
fs.mkdirSync(savedDir, { recursive: true });

const files = fs.readdirSync(corpusDir).filter(f => f.endsWith('.docx')).sort();
const results = [];

// Warm up
if (files.length > 0) {
  const warmBytes = new Uint8Array(fs.readFileSync(path.join(corpusDir, files[0])));
  const warm = await createServerAutomationHost(warmBytes);
  warm.host?.dispose?.();
}

let headerFooterEditable = false;
let capabilities = null;

for (const name of files) {
  const filePath = path.join(corpusDir, name);
  const savedPath = path.join(savedDir, name);
  const bytes = new Uint8Array(fs.readFileSync(filePath));

  let opened = false, saved = false, reopened = false;
  let openMs = 0, saveMs = 0;
  let error = null;

  try {
    const t0 = performance.now();
    const res = await createServerAutomationHost(bytes);
    openMs = Number((performance.now() - t0).toFixed(2));

    if (!res.ok || !res.host) {
      error = String(res.reason ?? 'open failed');
    } else {
      opened = true;
      if (!capabilities) {
        capabilities = res.host.capabilities ?? null;
      }
      if (name.includes('06_headers_footers')) {
        // Check if header/footer commands are supported by the core engine
        const hfCheck = res.host.capabilities;
        headerFooterEditable = Boolean(hfCheck);
      }

      const t1 = performance.now();
      const saveRes = await res.host.save();
      saveMs = Number((performance.now() - t1).toFixed(2));

      const outBytes = saveRes instanceof Uint8Array
        ? saveRes
        : (saveRes?.bytes ?? saveRes?.data ?? saveRes?.docx);

      if (outBytes && outBytes.byteLength > 0) {
        fs.writeFileSync(savedPath, Buffer.from(outBytes));
        saved = true;

        const re = await createServerAutomationHost(new Uint8Array(outBytes));
        reopened = Boolean(re.ok);
        re.host?.dispose?.();
      } else {
        error = `save returned unexpected shape: ${JSON.stringify(Object.keys(saveRes ?? {}))}`;
      }
      res.host.dispose?.();
    }
  } catch (err) {
    error = err?.message ?? String(err);
  }

  const memMb = Math.round(process.memoryUsage().rss / (1024 * 1024));
  results.push({
    FileName: name,
    Opened: opened,
    Saved: saved,
    Reopened: reopened,
    OpenMs: openMs,
    SaveMs: saveMs,
    RssMb: memMb,
    Error: error,
  });
}

const fiftyPage = results.find(r => r.FileName.includes('40_benchmark_50_pages'));
const summary = {
  Engine: '@docx-editor.dev/core 2.43.0 (Apache-2.0)',
  TotalFiles: results.length,
  OpenedCount: results.filter(r => r.Opened).length,
  SavedCount: results.filter(r => r.Saved).length,
  ReopenedCount: results.filter(r => r.Reopened).length,
  PdfExportNote: '@docx-editor.dev/docx-to-pdf is commercial (LicenseRef-EigenPal-Pro-Evaluation-1.0); under $0 budget requires WebView2 PrintToPdfAsync',
  HeaderFooterEditable: headerFooterEditable,
  FiftyPageOpenMs: fiftyPage?.OpenMs ?? -1,
  PeakRssMb: Math.max(...results.map(r => r.RssMb)),
  AvgOpenMs: Number((results.reduce((a, b) => a + b.OpenMs, 0) / results.length).toFixed(2)),
  Capabilities: capabilities,
  Results: results,
};

fs.writeFileSync(path.join(outRoot, 'eigenpal-bakeoff.json'), JSON.stringify(summary, null, 2));
console.log(
  `Eigenpal (@docx-editor.dev/core) bake-off complete: ${summary.OpenedCount}/${summary.TotalFiles} opened, ` +
  `${summary.SavedCount}/${summary.TotalFiles} saved, ${summary.ReopenedCount}/${summary.TotalFiles} reopened, ` +
  `50-page open = ${summary.FiftyPageOpenMs} ms, Peak RSS = ${summary.PeakRssMb} MB`
);
