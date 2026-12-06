"""
Deep OOXML structural + text fidelity comparison between:
  - Original 40-file corpus
  - Syncfusion SfRichTextBoxAdv.WPF 35.2.15 saved .docx
  - @docx-editor.dev/core 2.43.0 (Eigenpal) saved .docx
Plus renders key Syncfusion PDFs to PNGs for visual inspection.
"""
import json
import re
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path
import pymupdf

ROOT = Path(__file__).parent
CORPUS = ROOT / "corpus"
RESULTS = ROOT / "results"
SF_SAVED = RESULTS / "syncfusion" / "saved"
EP_SAVED = RESULTS / "eigenpal" / "saved"
SF_PDF = RESULTS / "syncfusion" / "pdf"
PNG_OUT = RESULTS / "visual_renders"
PNG_OUT.mkdir(parents=True, exist_ok=True)

W_NS = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"


def inspect_docx(path: Path, strip_sf_watermark: bool = False):
    with zipfile.ZipFile(path, "r") as z:
        names = set(z.namelist())
        doc_xml = z.read("word/document.xml")
        root = ET.fromstring(doc_xml)

        paras = []
        for p in root.iter(f"{W_NS}p"):
            txt = "".join(t.text or "" for t in p.iter(f"{W_NS}t")).strip()
            if strip_sf_watermark and ("trial version of Syncfusion" in txt or "Syncfusion Essential" in txt):
                continue
            if txt:
                paras.append(txt)

        full_text = re.sub(r"\s+", " ", " ".join(paras)).strip()

        media_count = sum(1 for n in names if n.startswith("word/media/"))
        has_headers = any(n.startswith("word/header") and n.endswith(".xml") for n in names)
        has_footers = any(n.startswith("word/footer") and n.endswith(".xml") for n in names)
        has_footnotes = "word/footnotes.xml" in names and b"footnote" in z.read("word/footnotes.xml")
        has_comments = "word/comments.xml" in names and b"comment" in z.read("word/comments.xml")
        has_tracked = (len(list(root.iter(f"{W_NS}ins"))) > 0) or (len(list(root.iter(f"{W_NS}del"))) > 0)
        has_landscape = any(pg.attrib.get(f"{W_NS}orient") == "landscape" for pg in root.iter(f"{W_NS}pgSz"))
        table_count = len(list(root.iter(f"{W_NS}tbl")))

        return {
            "text": full_text,
            "words": full_text.split(),
            "media": media_count,
            "headers": has_headers,
            "footers": has_footers,
            "footnotes": has_footnotes,
            "comments": has_comments,
            "tracked": has_tracked,
            "landscape": has_landscape,
            "tables": table_count,
        }


def compare_engine(label: str, saved_dir: Path, strip_watermark: bool):
    files = sorted(CORPUS.glob("*.docx"))
    zero_loss = 0
    feature_checks = {
        "headers_preserved": 0, "headers_total": 0,
        "footers_preserved": 0, "footers_total": 0,
        "media_preserved": 0, "media_total": 0,
        "tables_preserved": 0, "tables_total": 0,
        "footnotes_preserved": 0, "footnotes_total": 0,
        "comments_preserved": 0, "comments_total": 0,
        "tracked_preserved": 0, "tracked_total": 0,
        "landscape_preserved": 0, "landscape_total": 0,
    }
    losses = []

    for f in files:
        orig = inspect_docx(f, False)
        saved = inspect_docx(saved_dir / f.name, strip_watermark)

        # Check every original word is still present in saved text (multiset/order tolerant)
        saved_words_set = set(saved["words"])
        missing_words = [w for w in orig["words"] if w not in saved_words_set]
        if len(missing_words) == 0:
            zero_loss += 1
        else:
            losses.append({"file": f.name, "missing_count": len(missing_words), "sample": missing_words[:8]})

        for feat in ["headers", "footers", "footnotes", "comments", "tracked", "landscape"]:
            if orig[feat]:
                feature_checks[f"{feat}_total"] += 1
                if saved[feat]:
                    feature_checks[f"{feat}_preserved"] += 1

        if orig["media"] > 0:
            feature_checks["media_total"] += 1
            if saved["media"] >= orig["media"]:
                feature_checks["media_preserved"] += 1

        if orig["tables"] > 0:
            feature_checks["tables_total"] += 1
            if saved["tables"] >= orig["tables"]:
                feature_checks["tables_preserved"] += 1

    return {
        "engine": label,
        "total": len(files),
        "zero_text_loss": zero_loss,
        "losses": losses,
        "features": feature_checks,
    }


def render_key_pdfs():
    key_files = [
        "04_freelance_sow_table.pdf",
        "05_merged_cells_table.pdf",
        "06_headers_footers_pagenums.pdf",
        "08_embedded_images.pdf",
        "09_section_breaks_landscape.pdf",
        "15_two_column_newsletter.pdf",
        "23_nested_table.pdf",
        "39_kitchen_sink_complex.pdf",
        "40_benchmark_50_pages.pdf",
    ]
    rendered = []
    for pdf_name in key_files:
        p = SF_PDF / pdf_name
        if not p.exists():
            continue
        doc = pymupdf.open(p)
        page_count = len(doc)
        # Render page 1 (and page 2 for landscape section break)
        pages_to_render = [0, 1] if "09_section_breaks" in pdf_name and page_count > 1 else [0]
        for idx in pages_to_render:
            pix = doc[idx].get_pixmap(dpi=120)
            out_png = PNG_OUT / f"{p.stem}_p{idx+1}.png"
            pix.save(out_png)
            rendered.append({"pdf": pdf_name, "page": idx + 1, "total_pages": page_count, "png": str(out_png), "w": pix.width, "h": pix.height})
        doc.close()
    return rendered


if __name__ == "__main__":
    sf_report = compare_engine("Syncfusion.SfRichTextBoxAdv.WPF 35.2.15", SF_SAVED, strip_watermark=True)
    ep_report = compare_engine("@docx-editor.dev/core 2.43.0 (Apache-2.0)", EP_SAVED, strip_watermark=False)
    renders = render_key_pdfs()

    out = {"syncfusion": sf_report, "eigenpal": ep_report, "visual_renders": renders}
    (RESULTS / "deep-fidelity-report.json").write_text(json.dumps(out, indent=2), encoding="utf-8")

    for rep in [sf_report, ep_report]:
        print(f"\n=== {rep['engine']} ===")
        print(f"Zero Text Loss: {rep['zero_text_loss']}/{rep['total']}")
        if rep["losses"]:
            print("Text losses:", rep["losses"])
        f = rep["features"]
        print(
            f"Headers: {f['headers_preserved']}/{f['headers_total']} | "
            f"Footers: {f['footers_preserved']}/{f['footers_total']} | "
            f"Media: {f['media_preserved']}/{f['media_total']} | "
            f"Tables: {f['tables_preserved']}/{f['tables_total']} | "
            f"Footnotes: {f['footnotes_preserved']}/{f['footnotes_total']} | "
            f"Comments: {f['comments_preserved']}/{f['comments_total']} | "
            f"TrackedChanges: {f['tracked_preserved']}/{f['tracked_total']} | "
            f"Landscape: {f['landscape_preserved']}/{f['landscape_total']}"
        )
    print(f"\nRendered {len(renders)} visual inspection PNGs to {PNG_OUT}")
