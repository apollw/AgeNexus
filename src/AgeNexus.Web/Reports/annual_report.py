"""Render the server-provided AgeNexus snapshot without network access."""
import json
import sys
from xml.sax.saxutils import escape

from reportlab.lib import colors
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import Paragraph, SimpleDocTemplate, Spacer, Table, TableStyle


MODES = dict(Standard="Padrão", Conquest="Conquista", Regicide="Regicídio",
             KingOfTheHill="Rei da Colina", WonderRace="Corrida das Maravilhas",
             DefendTheWonder="Defender a Maravilha", CaptureTheRelic="Capturar a Relíquia",
             SuddenDeath="Morte Súbita", DeathMatch="Combate Mortal",
             EmpireWars="Guerras de Impérios", BattleRoyale="Battle Royale")
SHORT_RESULTS = dict(Victory="V", Defeat="D", Draw="E")
INK = colors.HexColor("#173930")
GOLD = colors.HexColor("#C99A48")


def record_value(value, kind):
    if kind == "Duration":
        hours, remainder = divmod(int(value), 3600)
        minutes, seconds = divmod(remainder, 60)
        return f"{hours:02}:{minutes:02}:{seconds:02}"
    formatted = f"{value:.2f}".rstrip("0").rstrip(".").replace(".", ",")
    return formatted + "%" if kind == "Percentage" else formatted


def render(data, output):
    for name, file in [("Text", "DejaVuSans.ttf"), ("Heading", "DejaVuSans-Bold.ttf")]:
        pdfmetrics.registerFont(TTFont(name, "/usr/share/fonts/truetype/dejavu/" + file))
    normal = ParagraphStyle("normal", fontName="Text", fontSize=9, leading=13, textColor=INK)
    small = ParagraphStyle("small", parent=normal, fontSize=8, leading=10)
    title = ParagraphStyle("title", parent=normal, fontName="Heading", fontSize=22, leading=27)
    heading = ParagraphStyle("heading", parent=normal, fontName="Heading",
                             fontSize=14, leading=19, spaceBefore=15, spaceAfter=6,
                             keepWithNext=True)
    header = ParagraphStyle("header", parent=small, fontName="Heading", textColor=colors.white)

    def line(value, style=normal):
        return Paragraph(escape(str(value)), style)

    def table(caption, labels, rows, widths):
        caption_row = [line(caption, heading)] + [""] * (len(labels) - 1)
        result = Table([caption_row, [line(v, header) for v in labels], *rows],
                       colWidths=widths, repeatRows=2, spaceBefore=8)
        result.setStyle(TableStyle([
            ("SPAN", (0, 0), (-1, 0)),
            ("LEFTPADDING", (0, 0), (-1, 0), 0),
            ("BACKGROUND", (0, 1), (-1, 1), INK),
            ("ROWBACKGROUNDS", (0, 2), (-1, -1), [colors.HexColor("#F5F1E7"), colors.white]),
            ("VALIGN", (0, 0), (-1, -1), "TOP"),
            ("TOPPADDING", (0, 0), (-1, -1), 3),
            ("BOTTOMPADDING", (0, 0), (-1, -1), 3),
        ]))
        return result

    story = [line(f"Relatório anual · {data['Year']}", title),
             line(f"Emissão: {data['Issued']}  |  {len(data['Matches'])} partidas validadas"),
             Spacer(1, 4), line("Rankings na emissão", heading),
             line("Classificação acumulada do AgeNexus, sem recorte anual de pontuação.")]
    for board in data["Boards"]:
        if not board["Entries"]:
            story.append(line(board["Title"], heading))
            story.append(line("Nenhum participante elegível."))
            continue
        labels = ["#", "Participante", "Média", "Amostras", "MVPs"] if board["IsAi"] else [
            "#", "Participante", "Pontuação", "Partidas", "Situação"]
        rows = []
        for entry in board["Entries"]:
            score = f"{entry['Score']:.2f}".rstrip("0").rstrip(".").replace(".", ",")
            last = entry["MvpAwards"] if board["IsAi"] else (
                "Provisório" if entry["IsProvisional"] else "Classificado")
            rows.append([line(v, small) for v in [entry["Position"], entry["DisplayName"],
                                                 score, entry["ValidatedMatches"], last]])
        story.append(table(board["Title"], labels, rows, [33, 215, 80, 65, 102]))

    records = data.get("Records", [])
    if records:
        rows = []
        for record in sorted(records, key=lambda item: (item["Category"], item["IsNegative"], item["Title"])):
            category = record["Category"] + (" (-)" if record["IsNegative"] else "")
            rows.append([line(v, small) for v in [
                category, record["Title"], record["Leader"], record_value(record["Value"], record["Kind"])
            ]])
        story.append(Spacer(1, 6))
        story.append(line("Recordes acumulados na emissão. (-) indica recorde negativo.", small))
        story.append(table("Recordes gerais", ["Categoria", "Recorde", "Líder", "Marca"],
                           rows, [80, 200, 147, 68]))
    else:
        story.extend([line("Recordes gerais", heading), line("Ainda não há marcas registradas.", small)])

    if not data["Matches"]:
        story.append(line("Partidas validadas do ano", heading))
        story.append(line("Ainda não há partidas validadas no ano."))
    else:
        rows = []
        for match in data["Matches"]:
            matchup = []
            for team in match["Teams"]:
                result = SHORT_RESULTS.get(team["Result"], "-")
                matchup.append(f"{team['Position']} ({result}): " + ", ".join(team["Players"]))
            rows.append([line(match["Date"], small),
                         line(f"{match['Map']} / {MODES.get(match['Mode'], 'Outro')}", small),
                         line(" | ".join(matchup), small)])
        story.append(table("Partidas validadas do ano",
                           ["Data e hora", "Mapa / modo", "Equipes: V vitória, D derrota, E empate"],
                           rows, [93, 108, 294]))

    def frame(canvas, doc):
        canvas.setFont("Heading", 9)
        canvas.setFillColor(INK)
        canvas.drawString(44, A4[1] - 29, "AGE NEXUS  /  CRÔNICAS")
        canvas.setStrokeColor(GOLD)
        canvas.line(44, A4[1] - 36, A4[0] - 44, A4[1] - 36)
        canvas.setFont("Text", 8)
        canvas.drawRightString(A4[0] - 44, 27, f"Página {doc.page}")

    doc = SimpleDocTemplate(output, pagesize=A4, leftMargin=44, rightMargin=44,
                            topMargin=52, bottomMargin=44, title=f"AgeNexus - Relatório {data['Year']}",
                            author="AgeNexus")
    doc.build(story, onFirstPage=frame, onLaterPages=frame)


if __name__ == "__main__":
    with open(sys.argv[1], encoding="utf-8") as source:
        render(json.load(source), sys.argv[2])
