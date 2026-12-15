from pathlib import Path

from docx import Document
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.shared import Inches, Pt
from docx.oxml import OxmlElement
from docx.oxml.ns import qn


DOCS_DIR = Path(__file__).resolve().parent
ROOT = DOCS_DIR.parent
SCREENSHOTS = DOCS_DIR / "screenshots"
OUTPUT = DOCS_DIR / "KasaSync_System_Programming_Documentation.docx"


PARTICIPANTS = [
    "1. Daniel Muthuri Mungathia ~ CT203/119099/24",
    "2. Stephen Mutuku Nthiwa ~ CT203/117690/24",
    "3. Reuben Wafula ~ CT203/119096/24",
]

SCREEN_GROUPS = [
    {
        "title": "HQ Operations Dashboard (KasaSync.HqApp/Views/MainWindow.cs)",
        "description": "HQ operations screens for live branch connections, stock allocation, transaction activity, memos, and system-call telemetry.",
        "screenshots": [
            "01-hq-dashboard.png",
            "02-hq-restock-products.png",
            "03-hq-memos-sales-targeted.png",
            "03-hq-memos-sales-all-branches.png",
        ],
        "source": "KasaSync.HqApp/Views/MainWindow.cs",
    },
    {
        "title": "Branch Point of Sale (KasaSync.BranchApp/Views/MainWindow.cs)",
        "description": "Branch screens for checkout, durable sales history, and offline-safe communication with HQ.",
        "screenshots": [
            "04-branch-pos-cart..png",
            "05-branch-pos-purchase-history.png",
            "06-branch-messaging.png",
        ],
        "source": "KasaSync.BranchApp/Views/MainWindow.cs",
    },
]

MODULES = [
    {
        "title": "Core Engine — Write-Ahead Log",
        "description": "Fixed-size, checksummed records provide durable local sales and crash recovery.",
        "screenshot": "wal-engine.png",
        "source": "KasaSync.Core/Storage/WalEngine.cs",
    },
    {
        "title": "Core Engine — Memory-Mapped Inventory",
        "description": "A bounded binary inventory map supports fast stock reads and explicit durable flushes.",
        "screenshot": "inventory-engine.png",
        "source": "KasaSync.Core/Inventory/InventoryEngine.cs",
    },
    {
        "title": "TCP Sync Server — HQ Handler",
        "description": "Accepts branch sessions, validates frames, commits sales idempotently, and serves snapshots.",
        "screenshot": "tcp-sync-server.png",
        "source": "KasaSync.HqApp/Services/HqServer.cs",
    },
    {
        "title": "TCP Sync Client — Branch Handler",
        "description": "Replays durable local events after reconnect and applies acknowledgements and stock snapshots.",
        "screenshot": "tcp-sync-client.png",
        "source": "KasaSync.BranchApp/Services/BranchAgent.cs",
    },
    {
        "title": "Local IPC — Unix Domain Socket Handler",
        "description": "Provides local status and pending-payment confirmation commands over a private socket.",
        "screenshot": "unix-domain-socket-ipc.png",
        "source": "KasaSync.BranchApp/Services/BranchIpcServer.cs",
    },
    {
        "title": "TCP Wire Format — Binary Protocol Frames",
        "description": "Length-bounded, big-endian frames and CRC32 checks protect messages sent over TCP.",
        "screenshot": "protocol-frame.png",
        "source": "KasaSync.Core/Protocol/ProtocolFrame.cs",
    },
    {
        "title": "POSIX Native Interop",
        "description": "Declares the Linux calls used for file locking, durable writes, mapped-file flushes, and socket permissions.",
        "screenshot": "posix-native.png",
        "source": "KasaSync.Core/Properties/PosixNative.cs",
    },
    {
        "title": "Cross-Platform File Locking",
        "description": "Selects an exclusive POSIX flock or the corresponding Windows file lock.",
        "screenshot": "cross-platform-file-lock.png",
        "source": "KasaSync.Core/Storage/CrossPlatformFileLock.cs",
    },
]

ARCHITECTURE_ROWS = [
    (
        "WalEngine",
        "POSIX flock(LOCK_EX), write, fdatasync(); fsync() for critical reserve restocks; "
        "fixed binary records with CRC32. Windows uses a file lock and Flush(true).",
        "A branch can record sales while disconnected; durable append and recovery preserve "
        "transactions after process or power failure and allow safe replay when HQ returns.",
    ),
    (
        "InventoryEngine",
        "MemoryMappedFile / mmap-backed records, MemoryMappedViewAccessor.Flush(), and "
        "msync(MS_SYNC) on POSIX; disk flush on Windows.",
        "Fast local stock checks and branch-specific allocations keep checkout responsive "
        "offline while changes are explicitly flushed to persistent storage.",
    ),
    (
        "TCP Sync Server / Client",
        "System.Net.Sockets Socket APIs over IPv4 TCP; asynchronous accept, receive, and send "
        "(backed by the runtime's Linux socket polling).",
        "Reconnect and replay move sales, stock snapshots, memos, and branch messages across "
        "intermittent links without requiring every shop to be continuously online.",
    ),
    (
        "Unix Domain Socket IPC",
        "AF_UNIX stream socket, UnixDomainSocketEndPoint, chmod(0600), and a bounded "
        "newline-delimited local command stream. Windows uses current-user named pipes.",
        "A local operator can check branch sync status or confirm a pending simulated "
        "M-Pesa transaction without an HQ network connection.",
    ),
    (
        "Binary Protocol Serialization",
        "BinaryPrimitives with big-endian fields, length-prefixed payloads, strict UTF-8 "
        "where applicable, and CRC32 validation.",
        "Explicit framing and checksums detect malformed or corrupted messages on unreliable "
        "branch-to-HQ connections and keep protocol data bounded.",
    ),
    (
        "Avalonia UI",
        "Avalonia desktop controls and dispatcher; POSIX SIGINT/SIGTERM handlers request "
        "durable flushes before shutdown.",
        "HQ staff manage branches and allocations while branch staff sell, inspect receipts, "
        "and communicate locally-first during network outages.",
    ),
]


def shade_paragraph(paragraph, fill):
    properties = paragraph._p.get_or_add_pPr()
    shading = OxmlElement("w:shd")
    shading.set(qn("w:fill"), fill)
    properties.append(shading)


def set_cell_shading(cell, fill):
    shading = OxmlElement("w:shd")
    shading.set(qn("w:fill"), fill)
    cell._tc.get_or_add_tcPr().append(shading)


def add_source(document, source_path):
    path = ROOT / source_path
    source = path.read_text(encoding="utf-8-sig")
    for line in source.splitlines():
        paragraph = document.add_paragraph()
        paragraph.paragraph_format.space_before = Pt(0)
        paragraph.paragraph_format.space_after = Pt(0)
        paragraph.paragraph_format.line_spacing = Pt(10)
        paragraph.paragraph_format.left_indent = Inches(0.06)
        paragraph.paragraph_format.right_indent = Inches(0.04)
        paragraph.paragraph_format.widow_control = False
        shade_paragraph(paragraph, "F1F3F5")
        run = paragraph.add_run(line)
        run.font.name = "Consolas"
        run.font.size = Pt(8.5)
        run._element.rPr.rFonts.set(qn("w:eastAsia"), "Consolas")


def add_module(document, module):
    document.add_heading(module["title"], level=1)
    document.add_paragraph(module["description"])
    document.add_paragraph(f"Source file: {module['source']}")

    screenshot_name = module.get("screenshot")
    screenshot = SCREENSHOTS / screenshot_name if screenshot_name else None
    if screenshot is not None and screenshot.is_file():
        paragraph = document.add_paragraph()
        paragraph.alignment = WD_ALIGN_PARAGRAPH.CENTER
        paragraph.add_run().add_picture(str(screenshot), width=Inches(6.2))

    add_source(document, module["source"])
    document.add_page_break()


def add_screen_group(document, group):
    document.add_heading(group["title"], level=1)
    document.add_paragraph(group["description"])
    document.add_paragraph(f"Source file: {group['source']}")

    for screenshot_name in group["screenshots"]:
        screenshot = SCREENSHOTS / screenshot_name
        if screenshot.is_file():
            paragraph = document.add_paragraph()
            paragraph.alignment = WD_ALIGN_PARAGRAPH.CENTER
            paragraph.add_run().add_picture(str(screenshot), width=Inches(6.2))
        else:
            placeholder = document.add_paragraph()
            placeholder.alignment = WD_ALIGN_PARAGRAPH.CENTER
            run = placeholder.add_run(f"[INSERT SCREENSHOT: {screenshot_name}]")
            run.bold = True
            shade_paragraph(placeholder, "FFF2CC")

    add_source(document, group["source"])
    document.add_page_break()


def build_document():
    document = Document()
    section = document.sections[0]
    section.top_margin = Inches(0.65)
    section.bottom_margin = Inches(0.65)
    section.left_margin = Inches(0.7)
    section.right_margin = Inches(0.7)

    document.add_heading("Systems Programming Project Documentation — KasaSync", level=0)
    document.add_heading("Participants", level=1)
    for participant in PARTICIPANTS:
        document.add_paragraph(participant)

    document.add_heading("Architecture & System Calls Overview", level=1)
    table = document.add_table(rows=1, cols=3)
    table.style = "Light Shading Accent 1"
    headers = ("Subsystem", "Linux / OS primitives and implementation", "Kenyan retail offline-sync problem solved")
    for cell, text in zip(table.rows[0].cells, headers):
        cell.text = text
    for row in ARCHITECTURE_ROWS:
        cells = table.add_row().cells
        for cell, text in zip(cells, row):
            cell.text = text

    for row_index, row in enumerate(table.rows):
        for cell in row.cells:
            cell.vertical_alignment = 1
            for paragraph in cell.paragraphs:
                paragraph.paragraph_format.space_after = Pt(3)
                for run in paragraph.runs:
                    run.font.size = Pt(8.5)
            if row_index == 0:
                set_cell_shading(cell, "D9EAF7")
                for paragraph in cell.paragraphs:
                    for run in paragraph.runs:
                        run.bold = True

    document.add_page_break()
    for group in SCREEN_GROUPS:
        add_screen_group(document, group)
    for module in MODULES:
        add_module(document, module)

    document.save(OUTPUT)
    print(f"Generated {OUTPUT}")


if __name__ == "__main__":
    build_document()
