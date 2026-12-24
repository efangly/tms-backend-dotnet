# Draw PDF Reports with PDFsharp 6.2.4 in the .NET service

Supersedes [0001](0001-pure-go-pdf-reports.md) for the .NET build. The reasons for building Reports on the backend as background Report Jobs still hold; only the library changes.

The .NET service draws the PDF directly with PDFsharp, keeping the layout, embedded Sarabun font and the Thai tone-mark workaround of the Go version (PDFsharp does no OpenType mark positioning either). A spike drew 100,000 rows in about 2 seconds with a 77 MB peak working set.

PDFsharp is pinned to 6.2.4, the last MIT release: from 6.5 it is AGPL-3.0 or a paid commercial licence. The pinned version gets no further fixes, which we accept because it only writes documents from our own data and never parses a PDF. Upgrading means buying a licence or changing library.

We rejected QuestPDF (free only below a revenue threshold) and MigraDoc (builds the whole document model in memory and gives less control over the layout we are reproducing).
