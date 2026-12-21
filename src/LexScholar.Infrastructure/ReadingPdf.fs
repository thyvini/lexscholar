/// Renders a Markdown daily reading into a clean, readable A4 PDF attachment
/// using PdfPig's built-in PdfDocumentBuilder (zero new packages, zero Python).
module LexScholar.Infrastructure.ReadingPdf

open System
open System.Text
open LexScholar.Domain
open UglyToad.PdfPig.Content
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer

let private pageWidth = 595.28
let private pageHeight = 841.89
let private marginX = 50.0
let private marginTop = 54.0
let private marginBottom = 50.0
let private contentWidth = pageWidth - (marginX * 2.0)

/// Maps common non-WinAnsi Unicode punctuation to safe Latin-1/ASCII equivalents
/// so PdfPig Standard14Helvetica never throws on typographic characters from LLMs.
let private toWinAnsiSafe (text: string) : string =
    if isNull text then ""
    else
        let sb = StringBuilder(text.Length)
        for ch in text do
            match ch with
            | '\u2014' | '\u2013' -> sb.Append('-') |> ignore
            | '\u2018' | '\u2019' -> sb.Append('\'') |> ignore
            | '\u201C' | '\u201D' -> sb.Append('"') |> ignore
            | '\u2026' -> sb.Append("...") |> ignore
            | '\u2022' -> sb.Append('-') |> ignore
            | '\u00A0' -> sb.Append(' ') |> ignore
            | c when int c >= 32 && int c <= 255 -> sb.Append(c) |> ignore
            | c when Char.IsWhiteSpace c -> sb.Append(' ') |> ignore
            | _ -> ()
        sb.ToString().Replace("**", "").TrimEnd()

/// Simple conservative character-based line wrapper tuned for Helvetica metrics.
let private wrapLines (fontSize: float) (maxWidth: float) (text: string) : string list =
    let avgCharWidth = fontSize * 0.50
    let maxChars = max 20 (int (Math.Floor(maxWidth / avgCharWidth)))
    let words = text.Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)
    if words.Length = 0 then []
    else
        let lines = ResizeArray<string>()
        let mutable current = ""
        for word in words do
            if current.Length = 0 then
                current <- word
            elif current.Length + 1 + word.Length <= maxChars then
                current <- current + " " + word
            else
                lines.Add current
                current <- word
        if current.Length > 0 then lines.Add current
        Seq.toList lines

let render (projectName: string) (markdownBody: string) (sources: ReadingSource list) : byte array =
    use builder = new PdfDocumentBuilder()
    let regular = builder.AddStandard14Font(Standard14Font.Helvetica)
    let bold = builder.AddStandard14Font(Standard14Font.HelveticaBold)

    let mutable page = builder.AddPage(PageSize.A4)
    let mutable y = pageHeight - marginTop

    let ensureSpace needed =
        if y - needed < marginBottom then
            page <- builder.AddPage(PageSize.A4)
            y <- pageHeight - marginTop

    let drawBlock (font: PdfDocumentBuilder.AddedFont) (fontSize: float) (lineHeight: float) (indent: float) (spaceAfter: float) (rawText: string) =
        let safe = toWinAnsiSafe rawText
        let lines = wrapLines fontSize (contentWidth - indent) safe
        for line in lines do
            ensureSpace lineHeight
            page.AddText(line, fontSize, PdfPoint(marginX + indent, y), font) |> ignore
            y <- y - lineHeight
        y <- y - spaceAfter

    // Header
    drawBlock bold 16.0 20.0 0.0 4.0 "Leitura LexScholar"
    if not (String.IsNullOrWhiteSpace projectName) then
        drawBlock regular 10.5 14.0 0.0 14.0 ($"Projeto: {projectName.Trim()}")
    else
        y <- y - 10.0

    // Markdown body
    let normalized = (if isNull markdownBody then "" else markdownBody).Replace("\r\n", "\n").Replace("\r", "\n")
    for rawLine in normalized.Split('\n') do
        let line = rawLine.Trim()
        if line.Length = 0 then
            y <- y - 6.0
        elif line.StartsWith("### ") then
            ensureSpace 24.0
            drawBlock bold 11.5 15.0 0.0 4.0 (line.Substring(4).Trim())
        elif line.StartsWith("## ") then
            ensureSpace 28.0
            y <- y - 4.0
            drawBlock bold 13.0 17.0 0.0 5.0 (line.Substring(3).Trim())
        elif line.StartsWith("# ") then
            ensureSpace 32.0
            y <- y - 6.0
            drawBlock bold 15.0 19.0 0.0 6.0 (line.Substring(2).Trim())
        elif line.StartsWith("> ") || line = ">" then
            let content = if line.StartsWith("> ") then line.Substring(2).Trim() else ""
            if content.Length > 0 then
                drawBlock regular 10.0 14.0 18.0 4.0 ($"\"{content}\"")
        elif line.StartsWith("- ") || line.StartsWith("* ") then
            drawBlock regular 10.5 14.5 14.0 3.0 ($"- {line.Substring(2).Trim()}")
        else
            drawBlock regular 10.5 14.5 0.0 4.0 line

    // Sources footer
    if not (isNull (box sources)) && not sources.IsEmpty then
        ensureSpace 32.0
        y <- y - 8.0
        drawBlock bold 12.0 16.0 0.0 4.0 "Fontes utilizadas"
        for source in sources do
            drawBlock regular 9.5 13.0 12.0 2.0 ($"- {source.FileName}")

    y <- y - 10.0
    drawBlock regular 8.5 11.5 0.0 0.0
        "Aviso: Esta leitura foi gerada com auxilio de inteligencia artificial a partir das fontes do projeto e deve ser verificada antes do uso academico."

    builder.Build()
