"""
Builds a 40-file realistic DOCX test corpus for Phase 0 engine bake-off.
Covers: freelance docs, Word templates, tables, merged cells, images, headers/footers,
page numbers, footnotes, numbered/bulleted lists, comments, tracked changes (w:ins/w:del),
section breaks, landscape pages, hyperlinks, multi-column layouts, RTL/Unicode,
and a 50-page performance benchmark document.
"""
import io
import os
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path
from PIL import Image, ImageDraw
import docx
from docx.shared import Inches, Pt, RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.section import WD_ORIENT, WD_SECTION
from docx.oxml import OxmlElement, parse_xml
from docx.oxml.ns import qn, nsdecls

CORPUS_DIR = Path(__file__).parent / "corpus"
CORPUS_DIR.mkdir(parents=True, exist_ok=True)


def make_png_bytes(width=320, height=180, color=(41, 98, 255), label="Chart"):
    img = Image.new("RGB", (width, height), color)
    draw = ImageDraw.Draw(img)
    draw.rectangle([10, 10, width - 10, height - 10], outline=(255, 255, 255), width=3)
    draw.line([20, height - 30, width - 20, 30], fill=(255, 220, 80), width=4)
    draw.text((24, 24), label, fill=(255, 255, 255))
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    buf.seek(0)
    return buf


def add_hyperlink(paragraph, text, url):
    part = paragraph.part
    r_id = part.relate_to(url, docx.opc.constants.RELATIONSHIP_TYPE.HYPERLINK, is_external=True)
    hyperlink = OxmlElement("w:hyperlink")
    hyperlink.set(qn("r:id"), r_id)
    new_run = OxmlElement("w:r")
    rPr = OxmlElement("w:rPr")
    c = OxmlElement("w:color")
    c.set(qn("w:val"), "1155CC")
    u = OxmlElement("w:u")
    u.set(qn("w:val"), "single")
    rPr.append(c)
    rPr.append(u)
    new_run.append(rPr)
    t = OxmlElement("w:t")
    t.text = text
    new_run.append(t)
    hyperlink.append(new_run)
    paragraph._p.append(hyperlink)


def add_page_number(run):
    fldChar1 = parse_xml(r'<w:fldChar %s w:fldCharType="begin"/>' % nsdecls("w"))
    instrText = parse_xml(r'<w:instrText %s xml:space="preserve"> PAGE </w:instrText>' % nsdecls("w"))
    fldChar2 = parse_xml(r'<w:fldChar %s w:fldCharType="separate"/>' % nsdecls("w"))
    fldChar3 = parse_xml(r'<w:fldChar %s w:fldCharType="end"/>' % nsdecls("w"))
    run._r.append(fldChar1)
    run._r.append(instrText)
    run._r.append(fldChar2)
    run._r.append(fldChar3)


def shade_cell(cell, hex_color):
    shading = parse_xml(f'<w:shd {nsdecls("w")} w:fill="{hex_color}"/>')
    cell._tc.get_or_add_tcPr().append(shading)


def add_tracked_change(paragraph, deleted_text, inserted_text, author="Chris", date="2026-12-06T12:00:00Z"):
    del_el = parse_xml(
        f'<w:del {nsdecls("w")} w:id="101" w:author="{author}" w:date="{date}">'
        f'<w:r><w:delText xml:space="preserve">{deleted_text}</w:delText></w:r></w:del>'
    )
    ins_el = parse_xml(
        f'<w:ins {nsdecls("w")} w:id="102" w:author="{author}" w:date="{date}">'
        f'<w:r><w:t xml:space="preserve">{inserted_text}</w:t></w:r></w:ins>'
    )
    paragraph._p.append(del_el)
    paragraph._p.append(ins_el)


def inject_comments_part(docx_path: Path, comment_text: str, author="Reviewer"):
    """Inject a minimal valid word/comments.xml and comment markers into an existing .docx."""
    tmp = docx_path.with_suffix(".tmp.docx")
    with zipfile.ZipFile(docx_path, "r") as zin, zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED) as zout:
        for item in zin.infolist():
            data = zin.read(item.filename)
            if item.filename == "[Content_Types].xml":
                text = data.decode("utf-8")
                if "comments.xml" not in text:
                    override = '<Override PartName="/word/comments.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.comments+xml"/>'
                    text = text.replace("</Types>", override + "</Types>")
                data = text.encode("utf-8")
            elif item.filename == "word/_rels/document.xml.rels":
                text = data.decode("utf-8")
                if "comments.xml" not in text:
                    rel = '<Relationship Id="rId999" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments" Target="comments.xml"/>'
                    text = text.replace("</Relationships>", rel + "</Relationships>")
                data = text.encode("utf-8")
            elif item.filename == "word/document.xml":
                text = data.decode("utf-8")
                marker = '<w:commentRangeStart w:id="0"/><w:r><w:t xml:space="preserve"> [Annotated clause] </w:t></w:r><w:commentRangeEnd w:id="0"/><w:r><w:commentReference w:id="0"/></w:r>'
                text = text.replace("</w:p>", marker + "</w:p>", 1)
                data = text.encode("utf-8")
            zout.writestr(item, data)
        comments_xml = (
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            '<w:comments xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
            f'<w:comment w:id="0" w:author="{author}" w:date="2026-12-06T12:00:00Z" w:initials="RV">'
            f'<w:p><w:r><w:t>{comment_text}</w:t></w:r></w:p>'
            '</w:comment></w:comments>'
        )
        zout.writestr("word/comments.xml", comments_xml.encode("utf-8"))
    tmp.replace(docx_path)


def inject_footnote_part(docx_path: Path, footnote_text: str):
    """Inject a minimal valid word/footnotes.xml and a footnote reference."""
    tmp = docx_path.with_suffix(".tmp.docx")
    with zipfile.ZipFile(docx_path, "r") as zin, zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED) as zout:
        for item in zin.infolist():
            data = zin.read(item.filename)
            if item.filename == "[Content_Types].xml":
                text = data.decode("utf-8")
                if "footnotes.xml" not in text:
                    override = '<Override PartName="/word/footnotes.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footnotes+xml"/>'
                    text = text.replace("</Types>", override + "</Types>")
                data = text.encode("utf-8")
            elif item.filename == "word/_rels/document.xml.rels":
                text = data.decode("utf-8")
                if "footnotes.xml" not in text:
                    rel = '<Relationship Id="rId998" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes" Target="footnotes.xml"/>'
                    text = text.replace("</Relationships>", rel + "</Relationships>")
                data = text.encode("utf-8")
            elif item.filename == "word/document.xml":
                text = data.decode("utf-8")
                ref = '<w:r><w:rPr><w:vertAlign w:val="superscript"/></w:rPr><w:footnoteReference w:id="1"/></w:r>'
                text = text.replace("</w:p>", ref + "</w:p>", 1)
                data = text.encode("utf-8")
            zout.writestr(item, data)
        footnotes_xml = (
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            '<w:footnotes xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
            '<w:footnote w:type="separator" w:id="-1"><w:p><w:r><w:separator/></w:r></w:p></w:footnote>'
            '<w:footnote w:type="continuationSeparator" w:id="0"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:footnote>'
            f'<w:footnote w:id="1"><w:p><w:r><w:t xml:space="preserve"> {footnote_text}</w:t></w:r></w:p></w:footnote>'
            '</w:footnotes>'
        )
        zout.writestr("word/footnotes.xml", footnotes_xml.encode("utf-8"))
    tmp.replace(docx_path)


def save_doc(doc, filename):
    path = CORPUS_DIR / filename
    doc.save(path)
    return path


def build_all():
    created = []

    # 01. Plain simple letter
    d = docx.Document()
    d.add_heading("Simple Business Letter", level=1)
    d.add_paragraph("December 6, 2026")
    d.add_paragraph("Dear Client,\n\nThank you for choosing our services. This letter confirms our engagement starting next Monday.")
    d.add_paragraph("Sincerely,\nChris")
    created.append(save_doc(d, "01_simple_letter.docx"))

    # 02. Rich inline formatting (bold, italic, underline, strike, color, highlight, sub/super)
    d = docx.Document()
    d.add_heading("Inline Typography Showcase", level=1)
    p = d.add_paragraph()
    r = p.add_run("Bold text, "); r.bold = True
    r = p.add_run("italic text, "); r.italic = True
    r = p.add_run("underlined text, "); r.underline = True
    r = p.add_run("strikethrough text, "); r.font.strike = True
    r = p.add_run("crimson color, "); r.font.color.rgb = RGBColor(0xB9, 0x1C, 0x1C)
    r = p.add_run("H"); r2 = p.add_run("2"); r2.font.subscript = True; p.add_run("O and E=mc"); r3 = p.add_run("2"); r3.font.superscript = True
    p2 = d.add_paragraph()
    r = p2.add_run("Large 20pt Georgia Heading-like Run"); r.font.name = "Georgia"; r.font.size = Pt(20)
    created.append(save_doc(d, "02_rich_inline_formatting.docx"))

    # 03. Multi-level headings & document outline
    d = docx.Document()
    d.add_heading("Architecture Specification", level=0)
    for i in range(1, 5):
        d.add_heading(f"Section {i}: Subsystem Overview", level=1)
        d.add_paragraph(f"Detailed technical description for section {i} covering design constraints and trade-offs.")
        d.add_heading(f"Section {i}.1: Implementation Notes", level=2)
        d.add_paragraph("All modules communicate over deterministic local interfaces with zero cloud dependencies.")
        d.add_heading(f"Section {i}.1.1: Edge Cases", level=3)
        d.add_paragraph("Handles empty inputs, malformed streams, and abrupt process termination gracefully.")
    created.append(save_doc(d, "03_headings_hierarchy.docx"))

    # 04. Freelance Statement of Work with pricing table
    d = docx.Document()
    d.add_heading("Statement of Work — Website Redesign", level=1)
    d.add_paragraph("Client: Acme Robotics Ltd. | Prepared by: Simple Fix Solutions | Date: Dec 6, 2026")
    t = d.add_table(rows=5, cols=4)
    t.style = "Table Grid"
    headers = ["Milestone", "Deliverable", "Timeline", "Fee (USD)"]
    for idx, h in enumerate(headers):
        t.rows[0].cells[idx].text = h
        shade_cell(t.rows[0].cells[idx], "1E3A8A")
        for p in t.rows[0].cells[idx].paragraphs:
            for r in p.runs:
                r.bold = True; r.font.color.rgb = RGBColor(0xFF, 0xFF, 0xFF)
    rows = [
        ("M1", "Discovery & Wireframes", "Week 1", "$1,500"),
        ("M2", "Design System & Prototype", "Week 2-3", "$3,000"),
        ("M3", "Production Implementation", "Week 4-5", "$4,500"),
        ("Total", "Fixed Price Engagement", "5 Weeks", "$9,000"),
    ]
    for r_idx, row in enumerate(rows, start=1):
        for c_idx, val in enumerate(row):
            t.rows[r_idx].cells[c_idx].text = val
    created.append(save_doc(d, "04_freelance_sow_table.docx"))

    # 05. Merged cells & shaded financial table
    d = docx.Document()
    d.add_heading("Quarterly Financial Summary", level=1)
    t = d.add_table(rows=5, cols=4)
    t.style = "Table Grid"
    t.cell(0, 0).merge(t.cell(0, 3))
    t.cell(0, 0).text = "FY2026 Revenue Breakdown (Merged Header)"
    shade_cell(t.cell(0, 0), "E2E8F0")
    data = [
        ["Region", "Q1", "Q2", "Q3"],
        ["North America", "$120,000", "$145,000", "$168,000"],
        ["Europe", "$82,000", "$91,000", "$104,000"],
        ["APAC", "$41,000", "$55,000", "$69,000"],
    ]
    for r_idx, row in enumerate(data, start=1):
        for c_idx, val in enumerate(row):
            t.rows[r_idx].cells[c_idx].text = val
    created.append(save_doc(d, "05_merged_cells_table.docx"))

    # 06. Headers & Footers with page numbers across 3 pages
    d = docx.Document()
    sec = d.sections[0]
    sec.header.paragraphs[0].text = "CONFIDENTIAL — Internal Engineering Memo"
    fp = sec.footer.paragraphs[0]
    fp.alignment = WD_ALIGN_PARAGRAPH.RIGHT
    fp.add_run("Page ")
    add_page_number(fp.add_run())
    for p_idx in range(1, 4):
        d.add_heading(f"Page {p_idx} Report Content", level=1)
        for _ in range(8):
            d.add_paragraph("Lorem ipsum dolor sit amet, consectetur adipiscing elit. Sed do eiusmod tempor incididunt ut labore et dolore magna aliqua.")
        if p_idx < 3:
            d.add_page_break()
    created.append(save_doc(d, "06_headers_footers_pagenums.docx"))

    # 07. Different First Page header/footer
    d = docx.Document()
    sec = d.sections[0]
    sec.different_first_page_header_footer = True
    sec.first_page_header.paragraphs[0].text = "COVER PAGE HEADER (Page 1 Only)"
    sec.header.paragraphs[0].text = "RUNNING HEADER (Pages 2+)"
    d.add_heading("Cover Page Title", level=0)
    d.add_paragraph("Executive summary on cover page.")
    d.add_page_break()
    d.add_heading("Chapter 1", level=1)
    d.add_paragraph("Running header should appear on this page and differ from page 1.")
    created.append(save_doc(d, "07_different_first_page_header.docx"))

    # 08. Embedded PNG images (multiple sizes)
    d = docx.Document()
    d.add_heading("Product Telemetry & Charts", level=1)
    d.add_paragraph("Figure 1 shows latency distribution across cold starts:")
    d.add_picture(make_png_bytes(420, 200, (30, 64, 175), "Latency Chart"), width=Inches(4.5))
    d.add_paragraph("Figure 2 shows memory footprint under 20 open tabs:")
    d.add_picture(make_png_bytes(300, 160, (16, 124, 16), "Memory Graph"), width=Inches(3.2))
    created.append(save_doc(d, "08_embedded_images.docx"))

    # 09. Landscape section break (portrait -> landscape -> portrait)
    d = docx.Document()
    d.add_heading("Portrait Introduction", level=1)
    d.add_paragraph("This first section is standard US Letter Portrait orientation.")
    sec2 = d.add_section(WD_SECTION.NEW_PAGE)
    sec2.orientation = WD_ORIENT.LANDSCAPE
    sec2.page_width, sec2.page_height = sec2.page_height, sec2.page_width
    d.add_heading("Landscape Wide Table Section", level=1)
    t = d.add_table(rows=4, cols=7)
    t.style = "Table Grid"
    for r in range(4):
        for c in range(7):
            t.cell(r, c).text = f"R{r}C{c} Metric"
    sec3 = d.add_section(WD_SECTION.NEW_PAGE)
    sec3.orientation = WD_ORIENT.PORTRAIT
    sec3.page_width, sec3.page_height = sec3.page_height, sec3.page_width
    d.add_heading("Portrait Conclusion", level=1)
    d.add_paragraph("Back to portrait orientation after the wide table.")
    created.append(save_doc(d, "09_section_breaks_landscape.docx"))

    # 10. Multi-level bulleted and numbered lists
    d = docx.Document()
    d.add_heading("Project Onboarding Checklist", level=1)
    for item in ["Clone repository", "Install .NET 10 SDK", "Run fast unit tests", "Configure user secrets"]:
        d.add_paragraph(item, style="List Number")
    d.add_heading("Key Principles", level=2)
    for item in ["Offline-first editing", "Zero telemetry", "Non-destructive sync conflicts"]:
        d.add_paragraph(item, style="List Bullet")
        d.add_paragraph(f"Detail note for {item}", style="List Bullet 2")
    created.append(save_doc(d, "10_numbered_bulleted_lists.docx"))

    # 11. Footnotes document
    d = docx.Document()
    d.add_heading("Academic Essay with Footnotes", level=1)
    d.add_paragraph("Modern desktop word processors must balance rendering accuracy with low memory overhead.")
    d.add_paragraph("Second paragraph discussing OOXML round-trip preservation.")
    p11 = save_doc(d, "11_footnotes.docx")
    inject_footnote_part(p11, "See ECMA-376 Part 1, Section 17.11 for footnote XML structure.")
    created.append(p11)

    # 12. Comments / annotations document
    d = docx.Document()
    d.add_heading("Contract Review with Comments", level=1)
    d.add_paragraph("Payment terms shall be Net 15 upon delivery of the final milestone.")
    d.add_paragraph("Intellectual property transfers upon receipt of full payment.")
    p12 = save_doc(d, "12_comments.docx")
    inject_comments_part(p12, "Can we adjust this to Net 30 for enterprise clients?")
    created.append(p12)

    # 13. Tracked changes (w:ins / w:del)
    d = docx.Document()
    d.add_heading("Redlined Master Services Agreement", level=1)
    p = d.add_paragraph("The notice period for termination without cause shall be ")
    add_tracked_change(p, "thirty (30) days", "fourteen (14) days")
    p.add_run(" written notice.")
    created.append(save_doc(d, "13_tracked_changes.docx"))

    # 14. Hyperlinks & bookmarks
    d = docx.Document()
    d.add_heading("Reference Links & Resources", level=1)
    p = d.add_paragraph("Official documentation: ")
    add_hyperlink(p, "Google Drive API Scopes", "https://developers.google.com/drive/api/guides/api-specific-auth")
    p2 = d.add_paragraph("Microsoft docs: ")
    add_hyperlink(p2, "WinUI 3 & Windows App SDK", "https://learn.microsoft.com/windows/apps/winui/")
    created.append(save_doc(d, "14_hyperlinks.docx"))

    # 15. Multi-column newsletter layout
    d = docx.Document()
    sec = d.sections[0]
    cols = sec._sectPr.xpath("./w:cols")[0]
    cols.set(qn("w:num"), "2")
    cols.set(qn("w:space"), "720")
    d.add_heading("Monthly Engineering Digest", level=1)
    for i in range(12):
        d.add_paragraph(f"Article {i+1}: Shipping lightweight Windows apps requires disciplined profiling of startup time, memory allocation, and disk I/O.")
    created.append(save_doc(d, "15_two_column_newsletter.docx"))

    # 16. Unicode, accented European, CJK, Emoji
    d = docx.Document()
    d.add_heading("Internationalization & Unicode Test", level=1)
    d.add_paragraph("French: Café, résumé, naïve, œuvre, façade.")
    d.add_paragraph("German: Übergrößenträger, Straße, München.")
    d.add_paragraph("Spanish & Polish: Español, mañana, Łódź, żółć.")
    d.add_paragraph("Japanese: オフライン対応のドキュメントエディタ。")
    d.add_paragraph("Symbols & Math: €25 · £20 · © 2026 · ≥ 90% · α + β = γ · → ← ↑ ↓")
    created.append(save_doc(d, "16_unicode_multilingual.docx"))

    # 17. Resume / CV template (borderless layout table)
    d = docx.Document()
    d.add_heading("ALEXANDER MERCER", level=0)
    d.add_paragraph("Senior Systems Engineer · London, UK · alex@example.com")
    t = d.add_table(rows=3, cols=2)
    t.cell(0, 0).text = "2023–Present"
    t.cell(0, 1).text = "Staff Engineer, CloudSync Systems — Led desktop sync architecture in C#/.NET."
    t.cell(1, 0).text = "2020–2023"
    t.cell(1, 1).text = "Senior Developer, Northstar Tools — Built Windows desktop productivity apps."
    t.cell(2, 0).text = "Education"
    t.cell(2, 1).text = "BSc Computer Science, First-Class Honours"
    created.append(save_doc(d, "17_resume_template.docx"))

    # 18. Invoice template
    d = docx.Document()
    d.add_heading("INVOICE #2026-0412", level=1)
    d.add_paragraph("Bill To: Horizon Digital Media\nDue Date: December 20, 2026")
    t = d.add_table(rows=4, cols=4)
    t.style = "Table Grid"
    for idx, h in enumerate(["Description", "Qty", "Rate", "Amount"]):
        t.cell(0, idx).text = h
    for r_i, row in enumerate([("UX Audit", "10 hrs", "$125", "$1,250"), ("Frontend Build", "20 hrs", "$125", "$2,500"), ("Total Due", "", "", "$3,750")], 1):
        for c_i, v in enumerate(row):
            t.cell(r_i, c_i).text = v
    created.append(save_doc(d, "18_invoice_template.docx"))

    # 19. Meeting Minutes
    d = docx.Document()
    d.add_heading("Weekly Product Sync — Dec 6, 2026", level=1)
    d.add_paragraph("Attendees: Chris, Sam, Jordan")
    d.add_heading("Decisions", level=2)
    for x in ["Price at $25 one-time with 7-day trial", "Ship v1 on Microsoft Store only", "Keep read-only and export after trial"]:
        d.add_paragraph(x, style="List Bullet")
    d.add_heading("Action Items", level=2)
    for x in ["Complete Phase 0 engine bake-off", "Verify Google Drive drive.file round-trip"]:
        d.add_paragraph(x, style="List Number")
    created.append(save_doc(d, "19_meeting_minutes.docx"))

    # 20. Code & Monospace Technical Runbook
    d = docx.Document()
    d.add_heading("Deployment Runbook", level=1)
    p = d.add_paragraph()
    r = p.add_run("dotnet build -c Release\ndotnet test --filter Category!=Integration\n")
    r.font.name = "Consolas"; r.font.size = Pt(10)
    d.add_paragraph("Verify exit code 0 before tagging phase-N.")
    created.append(save_doc(d, "20_monospace_code_runbook.docx"))

    # 21. Custom margins & A4 paper size
    d = docx.Document()
    sec = d.sections[0]
    sec.page_width = Inches(8.27)
    sec.page_height = Inches(11.69)
    sec.left_margin = Inches(0.6)
    sec.right_margin = Inches(0.6)
    sec.top_margin = Inches(0.5)
    sec.bottom_margin = Inches(0.5)
    d.add_heading("A4 Narrow-Margin European Contract", level=1)
    for i in range(10):
        d.add_paragraph(f"Clause {i+1}: Standard commercial terms formatted for A4 printing with 0.6 inch margins.")
    created.append(save_doc(d, "21_a4_narrow_margins.docx"))

    # 22. Paragraph alignments, indents, and line spacing
    d = docx.Document()
    d.add_heading("Paragraph Layout & Spacing", level=1)
    for align, name in [(WD_ALIGN_PARAGRAPH.LEFT, "Left"), (WD_ALIGN_PARAGRAPH.CENTER, "Center"), (WD_ALIGN_PARAGRAPH.RIGHT, "Right"), (WD_ALIGN_PARAGRAPH.JUSTIFY, "Justified")]:
        p = d.add_paragraph(f"{name} aligned paragraph: " + "Consistent spacing and alignment are essential for professional documents. " * 3)
        p.alignment = align
        p.paragraph_format.line_spacing = 1.5
        p.paragraph_format.space_after = Pt(12)
    p_ind = d.add_paragraph("Indented block quote with left and right margins applied.")
    p_ind.paragraph_format.left_indent = Inches(0.75)
    p_ind.paragraph_format.right_indent = Inches(0.75)
    created.append(save_doc(d, "22_paragraph_spacing_alignment.docx"))

    # 23. Nested table inside a table cell
    d = docx.Document()
    d.add_heading("Nested Table Stress Test", level=1)
    outer = d.add_table(rows=2, cols=2)
    outer.style = "Table Grid"
    outer.cell(0, 0).text = "Outer Header Left"
    outer.cell(0, 1).text = "Outer Header Right"
    outer.cell(1, 0).text = "Summary Column"
    inner = outer.cell(1, 1).add_table(rows=2, cols=2)
    inner.style = "Table Grid"
    inner.cell(0, 0).text = "Inner A1"; inner.cell(0, 1).text = "Inner B1"
    inner.cell(1, 0).text = "Inner A2"; inner.cell(1, 1).text = "Inner B2"
    created.append(save_doc(d, "23_nested_table.docx"))

    # 24. Image inside a table cell
    d = docx.Document()
    d.add_heading("Product Catalog Grid", level=1)
    t = d.add_table(rows=2, cols=2)
    t.style = "Table Grid"
    t.cell(0, 0).text = "Widget Alpha"
    t.cell(0, 1).paragraphs[0].add_run().add_picture(make_png_bytes(160, 90, (220, 38, 38), "Alpha"), width=Inches(1.5))
    t.cell(1, 0).text = "Widget Beta"
    t.cell(1, 1).paragraphs[0].add_run().add_picture(make_png_bytes(160, 90, (37, 99, 235), "Beta"), width=Inches(1.5))
    created.append(save_doc(d, "24_images_in_table.docx"))

    # 25. Empty / brand-new minimal document
    d = docx.Document()
    d.add_paragraph("")
    created.append(save_doc(d, "25_empty_minimal.docx"))

    # 26. Single giant paragraph (1,500 words)
    d = docx.Document()
    d.add_heading("Long Continuous Paragraph Test", level=1)
    d.add_paragraph(" ".join([f"word{i}" for i in range(1500)]))
    created.append(save_doc(d, "26_single_long_paragraph.docx"))

    # 27. Many short paragraphs (200 lines — screenplay / transcript style)
    d = docx.Document()
    d.add_heading("Interview Transcript", level=1)
    for i in range(1, 101):
        d.add_paragraph(f"INTERVIEWER: Question number {i} regarding desktop productivity workflows?")
        d.add_paragraph(f"GUEST: Answer number {i} emphasizing speed, offline reliability, and zero subscriptions.")
    created.append(save_doc(d, "27_transcript_200_paragraphs.docx"))

    # 28. Legal NDA with numbered clauses
    d = docx.Document()
    d.add_heading("MUTUAL NON-DISCLOSURE AGREEMENT", level=1)
    for i in range(1, 13):
        d.add_heading(f"{i}. Covenant {i}", level=2)
        d.add_paragraph(f"Each party agrees to protect Confidential Information under Section {i} with at least the same degree of care used for its own proprietary materials.")
    created.append(save_doc(d, "28_legal_nda.docx"))

    # 29. Standard Operating Procedure (SOP) with callout box (1x1 shaded table)
    d = docx.Document()
    d.add_heading("SOP-014: Customer Refund Handling", level=1)
    box = d.add_table(rows=1, cols=1)
    box.style = "Table Grid"
    box.cell(0, 0).text = "WARNING: Verify Microsoft Store order ID before issuing manual credits."
    shade_cell(box.cell(0, 0), "FEF3C7")
    for step in ["Open Partner Center", "Locate transaction", "Confirm eligibility", "Log resolution"]:
        d.add_paragraph(step, style="List Number")
    created.append(save_doc(d, "29_sop_callout_box.docx"))

    # 30. Marketing One-Pager
    d = docx.Document()
    d.add_heading("Offline Docs Editor — Product Brief", level=0)
    d.add_paragraph("Write offline. Sync only what you choose. Pay once ($25).")
    d.add_picture(make_png_bytes(480, 180, (15, 23, 42), "Hero Banner"), width=Inches(5.0))
    d.add_heading("Why Switch?", level=2)
    for b in ["No monthly subscription", "100% offline editing", "Split view & mini window", "Google Drive compatible"]:
        d.add_paragraph(b, style="List Bullet")
    created.append(save_doc(d, "30_marketing_one_pager.docx"))

    # 31-38. Realistic varied business/academic/creative documents
    topics = [
        ("31_blog_post_draft.docx", "Why Local-First Desktop Apps Are Making a Comeback", 8),
        ("32_book_chapter_fiction.docx", "Chapter 4: The Quiet Harbor", 14),
        ("33_research_literature_review.docx", "Literature Review: Conflict-Free Sync Algorithms", 10),
        ("34_project_postmortem.docx", "Incident Postmortem #2026-09: Token Refresh Race", 7),
        ("35_employee_handbook_excerpt.docx", "Remote Work & Security Policy Handbook", 9),
        ("36_client_proposal_consulting.docx", "Q1 Advisory & Architecture Proposal", 8),
        ("37_press_release.docx", "FOR IMMEDIATE RELEASE: Independent Windows Docs App Launches", 6),
        ("38_recipe_and_shopping_list.docx", "Sourdough Focaccia — Baker's Percentages & Method", 6),
    ]
    for fname, title, paras in topics:
        d = docx.Document()
        d.add_heading(title, level=1)
        for j in range(paras):
            d.add_paragraph(f"Paragraph {j+1} of '{title}'. This realistic sample document verifies typography, wrapping, pagination, and lossless OOXML saving across varied prose lengths and punctuation—including em-dashes, \"smart quotes\", and numbers (123,456.78).")
        created.append(save_doc(d, fname))

    # 39. Kitchen-sink combined doc (headers + tables + image + lists + links + tracked changes + footnotes + comments)
    d = docx.Document()
    d.sections[0].header.paragraphs[0].text = "Kitchen Sink Comprehensive Fidelity Test"
    d.add_heading("Combined Complex OOXML Document", level=0)
    p = d.add_paragraph("Introductory paragraph with a link to ")
    add_hyperlink(p, "Example Spec", "https://example.com")
    p.add_run(" and tracked revision: ")
    add_tracked_change(p, "old draft value", "final approved value")
    d.add_picture(make_png_bytes(280, 140, (99, 102, 241), "Embedded Fig"), width=Inches(3.0))
    t = d.add_table(rows=3, cols=3)
    t.style = "Table Grid"
    for r in range(3):
        for c in range(3):
            t.cell(r, c).text = f"Cell ({r},{c})"
    for i in range(3):
        d.add_paragraph(f"Checklist item {i+1}", style="List Number")
    p39 = save_doc(d, "39_kitchen_sink_complex.docx")
    inject_footnote_part(p39, "Combined document footnote verification.")
    inject_comments_part(p39, "Combined document reviewer comment.")
    created.append(p39)

    # 40. 50-Page Performance Benchmark Document (Go criteria: open < 2 seconds!)
    d = docx.Document()
    d.sections[0].header.paragraphs[0].text = "50-Page Performance Benchmark Corpus Document"
    fp = d.sections[0].footer.paragraphs[0]
    fp.add_run("Benchmark Page ")
    add_page_number(fp.add_run())
    d.add_heading("50-Page Large Document Benchmark", level=0)
    for page in range(1, 51):
        d.add_heading(f"Chapter {page}: Long-Form Performance Test", level=1)
        for p_num in range(1, 5):
            d.add_paragraph(
                f"[Page {page}, Para {p_num}] Measuring open latency, layout time, memory consumption, and lossless serialization on a 50-page document. "
                "The quick brown fox jumps over the lazy dog while verifying paragraph metrics, line breaking, font kerning, and pagination stability. " * 2
            )
        if page % 10 == 0:
            t = d.add_table(rows=3, cols=4)
            t.style = "Table Grid"
            for r in range(3):
                for c in range(4):
                    t.cell(r, c).text = f"P{page}-R{r}C{c}"
        if page < 50:
            d.add_page_break()
    created.append(save_doc(d, "40_benchmark_50_pages.docx"))

    print(f"Generated {len(created)} corpus files in {CORPUS_DIR}")


if __name__ == "__main__":
    build_all()
