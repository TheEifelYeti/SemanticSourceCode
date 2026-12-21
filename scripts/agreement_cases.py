"""Frozen labels for the agreement sweep. The first 12 reuse the original English benchmark."""
from benchmark_search import CASES

GERMAN = [
    "Index nach einer Änderung am Quelltext aktualisieren",
    "Suche bei gewechseltem Embedding-Modell ablehnen",
    "Welche Funktionen rufen diese Methode auf?",
    "Winkel zwischen zwei Vektoren vergleichen",
    "Datenbank auf fehlende Vektoren und verwaiste Kanten prüfen",
    "Stabile Kennungen für überladene Methoden erzeugen",
    "Änderungen am Codeabschnitt über eine Prüfsumme erkennen",
    "Alle C#-Dateien rekursiv durchsuchen",
    "Lange Methoden an Anweisungsgrenzen aufteilen",
    "Gespeicherte Einbettungen vor der Anfrage beim Anbieter wiederverwenden",
    "Methodenaufrufe mit Roslyn-Symbolen auflösen",
    "Mehrere Texte in einer Anfrage an Ollama schicken",
]

ADDITIONAL = [
    ("SqliteVssDatabase", "DeleteChunksByFilePathAsync", "remove every chunk belonging to a deleted file", "Alle Abschnitte einer gelöschten Datei entfernen"),
    ("SqliteVssDatabase", "GetCalleesAsync", "which other methods does this function call", "Welche anderen Methoden ruft diese Funktion auf?"),
    ("SqliteVssDatabase", "SearchWithCosineFallbackAsync", "find similar code without the native extension", "Ähnlichen Code ohne native Erweiterung suchen"),
    ("SqliteVssDatabase", "InsertVecEmbeddingAsync", "store a vector in the virtual table", "Vektor in der virtuellen Tabelle speichern"),
    ("MethodChunker", "NeedsSplitting", "decide whether a method body is too large", "Ist der Methodenrumpf zu groß?"),
    ("CodeAnalyzer", "IsControllerFile", "detect whether a file contains a web controller", "Enthält die Datei einen Webcontroller?"),
    ("CodeAnalyzer", "GetHttpMethods", "read supported HTTP verbs from attributes", "HTTP-Verben aus Attributen auslesen"),
    ("CodeAnalyzer", "GetRouteTemplate", "combine the controller prefix with an endpoint route", "Routenpräfix mit dem Pfad des Endpunkts verbinden"),
    ("EmbeddingServiceFactory", "ResolveProviderOrder", "choose the order of embedding providers", "Reihenfolge der Embedding-Anbieter festlegen"),
    ("OllamaEmbeddingService", "TruncateText", "shorten input text to fit the length limit", "Eingabetext auf die maximale Länge kürzen"),
    ("EmbeddingCache", "Trim", "evict old cache entries when capacity is exceeded", "Alte Cache-Einträge bei Platzmangel löschen"),
    ("CodeAnalyzer", "GetDocumentation", "extract XML documentation from syntax nodes", "XML-Kommentare aus dem Syntaxbaum auslesen"),
    ("CodeAnalyzer", "CreatePropertyChunk", "turn a property declaration into a searchable chunk", "Eine Eigenschaft als Codeabschnitt erfassen"),
    ("SqliteVssDatabase", "GetImpactRadiusAsync", "find methods affected by a change across multiple call levels", "Betroffene Aufrufer über mehrere Ebenen ermitteln"),
    ("SqliteVssDatabase", "ConvertByteArrayToFloatArray", "decode a binary blob into floating point values", "Binärdaten in Gleitkommazahlen umwandeln"),
    ("SqliteVssDatabase", "LoadVectorModule", "load the native SQLite extension", "Native Vektorerweiterung für SQLite laden"),
    ("SqliteVssDatabase", "GetAllContentHashesAsync", "retrieve existing content hashes before indexing", "Alle vorhandenen Prüfsummen vor dem Indexieren laden"),
    ("EmbeddingCache", "Archive", "keep displaced vectors in history", "Ersetzte Vektoren im Verlauf speichern"),
    ("OllamaEmbeddingService", "SendFallbackSequentialAsync", "retry embeddings one at a time when batching fails", "Texte einzeln verarbeiten wenn die Stapelanfrage scheitert"),
    ("MethodChunker", "FindStatementInfo", "locate statement boundaries in the syntax tree", "Anweisungsgrenzen im Syntaxbaum finden"),
]

NEGATIVES = [
    ("plan a wedding in Rome", "Eine Hochzeit in Rom planen"),
    ("calculate lunar eclipses for Jupiter", "Mondfinsternisse für Jupiter berechnen"),
    ("water the garden at sunset", "Garten bei Sonnenuntergang bewässern"),
    ("compress an audio recording into mp3", "Tonaufnahme als MP3 komprimieren"),
    ("render a rotating cube with shaders", "Rotierenden Würfel mit Shadern zeichnen"),
    ("book train tickets from Munich", "Zugtickets ab München buchen"),
    ("parse a chess game in PGN", "Schachpartie im PGN-Format einlesen"),
    ("sort recipes by calories", "Rezepte nach Kalorien sortieren"),
    ("generate a weather forecast", "Wettervorhersage erstellen"),
    ("send payment to a bank account", "Zahlung an ein Bankkonto überweisen"),
    ("configure a bluetooth keyboard", "Bluetooth-Tastatur einrichten"),
    ("detect faces in a photograph", "Gesichter auf einem Foto erkennen"),
]


def queries():
    targets = [(*case, de) for case, de in zip(CASES, GERMAN, strict=True)] + ADDITIONAL
    for cls, name, en, de in targets:
        for kind, text in (("identifier", name), ("en", en), ("de", de)):
            yield kind, text, (cls, name)
    for en, de in NEGATIVES:
        yield "negative_en", en, None
        yield "negative_de", de, None
