# Vertragsverwaltung

Ticket-System für den technischen Support – Blazor Server (.NET 10), Radzen Blazor, SQLite, ASP.NET Core Identity.

## Start

```
dotnet run --project Vertragsverwaltung.csproj --launch-profile Vertragsverwaltung.Server
```

- Datenbank: `vertragsverwaltung.db` (wird beim ersten Start angelegt, `EnsureCreated`).
- Erster Admin: wird beim ersten Start aus `Seed:AdminUser` / `Seed:AdminPassword` (appsettings.Development.json) angelegt, falls noch kein Benutzer existiert. **Passwort nach dem ersten Login unter „Benutzer“ ändern** und den Seed-Eintrag entfernen.
- Schlüssel für die Verschlüsselung gespeicherter Passwörter/API-Keys: Ordner `keys/` (DataProtection) – mitsichern, sonst sind gespeicherte Passwörter nicht mehr lesbar.

## Auf einen Server veröffentlichen

- Auf dem Server läuft die App als **Production** – `appsettings.Development.json` wird dort **nicht** gelesen.
- Lokale Daten (Benutzer, Firmen, Tickets, Einstellungen) liegen in `vertragsverwaltung.db`, die Schlüssel für gespeicherte Passwörter in `keys/`. Beides wird **nicht** mitveröffentlicht. Zum Umziehen beides (bei gestoppter App) in den App-Ordner auf dem Server kopieren.
- Ohne Datenbank startet der Server leer. Admin anlegen bzw. Passwort zurücksetzen (im App-Ordner, App vorher stoppen):

  ```
  Vertragsverwaltung.exe --reset-admin admin <neues-passwort>
  ```
- Beim Start steht im Log, welche Datenbank verwendet wird und wie viele Benutzer es gibt.

## Funktionen

| Bereich | Umsetzung |
|---|---|
| Anmeldung | ASP.NET Core Identity, Cookie-Login, Rollen `Admin` / `Support` |
| Firmen / Ansprechpartner | Domänen, Telefon, vorrangiger Support-Mitarbeiter, Standard-Ansprechpartner |
| Schnell-Ticket | Firma öffnen → „Neues Ticket“: Titel „Support-Ticket“, Standard-Ansprechpartner, aktueller Benutzer. Termine, Kategorie, Priorität usw. unter „Erweitert“ |
| E-Mail-Versand | SMTP (MailKit), Antworten mit In-Reply-To/References + `[T-00001]` im Betreff (Thread-Zuordnung) |
| Anhänge | Drag & Drop in den E-Mail-Dialog, Screenshots per Strg+V → landen als Anhang, nicht im Text |
| Überwachtes Postfach | IMAP-Abruf ungelesener Mails (Intervall einstellbar). Antworten auf bestehende Tickets werden direkt zugeordnet, neue Mails werden **Ticket-Vorschläge** |
| Zuordnung | 1. Absender = bekannter Ansprechpartner, 2. Domäne der Firma, 3. sonst Vorschlag „neue Firma“ (Name aus Domäne) + „neuer Ansprechpartner“ (Name aus Absender, Telefon aus Signatur). Freemailer (gmx, web.de, gmail…) erzeugen keinen Firmenvorschlag |
| Benachrichtigung | In-App (Glocke + Toast in Echtzeit) an den vorrangigen Support-Mitarbeiter, sonst an alle |
| Wissensdatenbank | Standard-E-Mails mit Kategorie/Stichworten, im E-Mail-Dialog als Vorlage wählbar |
| KI | „KI-Vorschlag“ im E-Mail-Dialog: Anthropic, OpenAI oder Google Gemini (wählbar) wählt passende Artikel (auch mehrere) und formuliert die Antwort. API-Key unter Einstellungen |
| Telefonie (NFON) | Webhook `api/telephony/incoming?token=…&caller=…&extension=…` ordnet Anrufer per Telefonnummer (inkl. Durchwahl-Präfix) Firma/Ansprechpartner zu, legt optional Ticket an und benachrichtigt. Click-to-Call über Vorlage (`tel:{number}` oder http-URL) |
| Dashboard | Offene Tickets ohne Termin, Kalender (Tickets mit Termin), angemeldete Benutzer, Chat (alle / privat), letzte Anrufe |
| Import | CSV für Firmen, Ansprechpartner, Tickets; `.eml`-Dateien. Drag & Drop auf Import-Seite, auf eine geöffnete Firma (.eml / Ansprechpartner-CSV) oder ein Ticket (.eml) |

## Einrichtung IONOS Exchange

Unter **Einstellungen** Versand-Konto (SMTP) und überwachtes Postfach (IMAP) eintragen und mit „Verbindung testen“ prüfen.
Die vorbelegten Server (`smtp.exchange.ionos.eu:587`, `imap.exchange.ionos.eu:993`) bitte mit den Angaben in Ihrem IONOS-Kundenkonto abgleichen – die Servernamen unterscheiden sich je nach Tarif/Region.

## NFON

NFON bietet keine öffentliche Standard-Schnittstelle, die eine Webanwendung direkt abonnieren kann. Für eingehende Anrufe muss der Webhook von einer Komponente aufgerufen werden, die das Klingeln erkennt (z. B. URL-/CRM-Aktion im NFON-Desktop-Client „Cloudya“, ein CTI-Tool oder die NFON-Partner-API). Für Click-to-Call reicht meist `tel:{number}`, wenn Cloudya als Standard-App für Telefonie-Links registriert ist.

## Bekannte Grenzen / nächste Schritte

- Outlook-Desktop liefert beim Ziehen von Mails in den Browser keine Datei – Mail vorher als `.eml` speichern (`.msg` wird nicht gelesen).
- Schema über `EnsureCreated`: bei Modelländerungen auf EF-Migrationen umstellen.
- Benachrichtigung per E-Mail/Push an Mitarbeiter ist nicht umgesetzt (nur In-App).
