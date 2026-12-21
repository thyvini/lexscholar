/// Renders a Markdown daily reading into a clean, readable A4 PDF attachment
/// using PdfPig's built-in PdfDocumentBuilder (zero new packages, zero Python).
module LexScholar.Infrastructure.ReadingPdf

open System
open System.Globalization
open System.IO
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

let private regularFontCandidates =
    [ "/usr/share/fonts/noto/NotoSans-Regular.ttf"
      "/usr/share/fonts/liberation/LiberationSans-Regular.ttf"
      "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"
      "/usr/share/fonts/TTF/DejaVuSans.ttf"
      "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
      "/System/Library/Fonts/Supplemental/Arial.ttf" ]

let private boldFontCandidates =
    [ "/usr/share/fonts/noto/NotoSans-Bold.ttf"
      "/usr/share/fonts/liberation/LiberationSans-Bold.ttf"
      "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf"
      "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf"
      "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"
      "/System/Library/Fonts/Supplemental/Arial Bold.ttf" ]

let private findFirstFile (candidates: string list) : string option =
    candidates |> List.tryFind File.Exists

/// Keeps full Unicode punctuation/accents when using a TrueType font, only
/// stripping control characters and inline Markdown bold markers.
let private cleanUnicodeText (text: string) : string =
    if isNull text then ""
    else
        let sb = StringBuilder(text.Length)
        for ch in text do
            if not (Char.IsControl ch) then
                sb.Append(ch) |> ignore
            elif Char.IsWhiteSpace ch then
                sb.Append(' ') |> ignore
        sb.ToString().Replace("**", "").TrimEnd()

/// Fallback when no TrueType font is installed: folds diacritics to plain ASCII
/// so Standard14Font.Helvetica never throws InvalidOperationException on non-ASCII chars.
let private toAsciiSafe (text: string) : string =
    let normalized = (cleanUnicodeText text).Normalize(NormalizationForm.FormD)
    let sb = StringBuilder(normalized.Length)
    for ch in normalized do
        match ch with
        | '\u2014' | '\u2013' -> sb.Append('-') |> ignore
        | '\u2018' | '\u2019' -> sb.Append('\'') |> ignore
        | '\u201C' | '\u201D' -> sb.Append('"') |> ignore
        | '\u2026' -> sb.Append("...") |> ignore
        | '\u2022' -> sb.Append('-') |> ignore
        | '\u00A0' -> sb.Append(' ') |> ignore
        | c when CharUnicodeInfo.GetUnicodeCategory c = UnicodeCategory.NonSpacingMark -> ()
        | c when int c >= 32 && int c <= 126 -> sb.Append(c) |> ignore
        | c when Char.IsWhiteSpace c -> sb.Append(' ') |> ignore
        | _ -> ()
    sb.ToString().TrimEnd()

/// Simple conservative character-based line wrapper tuned for sans-serif metrics.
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

let private tryAddTrueType (builder: PdfDocumentBuilder) (candidates: string list) : PdfDocumentBuilder.AddedFont option =
    match findFirstFile candidates with
    | None -> None
    | Some path ->
        try Some (builder.AddTrueTypeFont(File.ReadAllBytes path))
        with _ -> None

let render (projectName: string) (markdownBody: string) (sources: ReadingSource list) : byte array =
    use builder = new PdfDocumentBuilder()
    let regularOpt = tryAddTrueType builder regularFontCandidates
    let boldOpt = tryAddTrueType builder boldFontCandidates
    let useUnicode = regularOpt.IsSome
    let regular =
        match regularOpt with
        | Some f -> f
        | None -> builder.AddStandard14Font(Standard14Font.Helvetica)
    let bold =
        match boldOpt with
        | Some f -> f
        | None when regularOpt.IsSome -> regularOpt.Value
        | None -> builder.AddStandard14Font(Standard14Font.HelveticaBold)
    let sanitize = if useUnicode then cleanUnicodeText else toAsciiSafe

    let mutable page = builder.AddPage(PageSize.A4)
    let mutable y = pageHeight - marginTop

    let ensureSpace needed =
        if y - needed < marginBottom then
            page <- builder.AddPage(PageSize.A4)
            y <- pageHeight - marginTop

    let drawBlock (font: PdfDocumentBuilder.AddedFont) (fontSize: float) (lineHeight: float) (indent: float) (spaceAfter: float) (rawText: string) =
        let safe = sanitize rawText
        let lines = wrapLines fontSize (contentWidth - indent) safe
        for line in lines do
            ensureSpace lineHeight
            try
                page.AddText(line, fontSize, PdfPoint(marginX + indent, y), font) |> ignore
            with :? InvalidOperationException ->
                page.AddText(toAsciiSafe line, fontSize, PdfPoint(marginX + indent, y), font) |> ignore
            y <- y - lineHeight
        y <- y - spaceAfter

    // Header
    drawBlock bold 16.0 21.0 0.0 4.0 "Leitura diária LexScholar"
    if not (String.IsNullOrWhiteSpace projectName) then
        drawBlock regular 10.5 14.5 0.0 14.0 ($"Projeto: {projectName.Trim()}")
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
            drawBlock bold 11.5 15.5 0.0 4.0 (line.Substring(4).Trim())
        elif line.StartsWith("## ") then
            ensureSpace 28.0
            y <- y - 5.0
            drawBlock bold 13.0 17.5 0.0 5.0 (line.Substring(3).Trim())
        elif line.StartsWith("# ") then
            ensureSpace 32.0
            y <- y - 6.0
            drawBlock bold 15.0 19.5 0.0 6.0 (line.Substring(2).Trim())
        elif line.StartsWith("> ") || line = ">" then
            let content = if line.StartsWith("> ") then line.Substring(2).Trim() else ""
            if content.Length > 0 then
                drawBlock regular 10.0 14.0 18.0 4.0 ($"\"{content}\"")
        elif line.StartsWith("- ") || line.StartsWith("* ") then
            drawBlock regular 10.5 14.5 14.0 3.0 ($"• {line.Substring(2).Trim()}")
        else
            drawBlock regular 10.5 14.5 0.0 4.0 line

    // Sources footer
    if not (isNull (box sources)) && not sources.IsEmpty then
        ensureSpace 32.0
        y <- y - 8.0
        drawBlock bold 12.0 16.0 0.0 4.0 "Fontes utilizadas"
        for source in sources do
            drawBlock regular 9.5 13.0 12.0 2.0 ($"• {source.FileName}")

    y <- y - 10.0
    drawBlock regular 8.5 11.5 0.0 0.0
        "Aviso: Esta leitura foi gerada com auxílio de inteligência artificial a partir das fontes do projeto e deve ser verificada antes do uso acadêmico."

    builder.Build()
