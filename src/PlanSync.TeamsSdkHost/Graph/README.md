# Module Graph

**Rôle :** tous les appels HTTP à Microsoft Graph, avec l'identité **application** du bot (celle qui a reçu le consentement RSC du propriétaire de l'équipe).

| Fichier | Ce qu'il fait |
|---|---|
| `GraphThreadReader.cs` | Lit **un** fil : la racine (`GET …/messages/{root}`), puis les réponses page par page (`GET …/messages/{root}/replies`), dans un budget de pages. Attend une fois si Graph répond 429/503 avec un `Retry-After` court. N'envoie jamais le jeton hors de `graph.microsoft.com`. Renvoie une raison **sans contenu** (`ThreadReadIssue`) au lieu de lever une exception. |
| `GraphFileReader.cs` | Télécharge **le seul** fichier du plan (P6) : métadonnées (type `.docx`, taille ≤ 5 Mo, `eTag`, lien `webUrl` en `https`) → contenu (redirection suivie **à la main**, sans le jeton) → métadonnées (même `eTag`, sinon les octets ne sont pas utilisés). Chaque échec devient un `PlanDocumentProblem`, jamais un octet du fichier. Depuis P8 : `TryReadVersionLabelAsync`, le numéro de version que les gens voient (« 2.0 »), au mieux, sans jamais lever d'exception. |
| `GraphFileWriter.cs` | **Le seul code qui écrit** (P8) : `createUploadSession` avec `If-Match` (la version est vérifiée **par le service**), puis un `PUT` unique vers l'URL d'envoi, **sans** jeton Graph (`https` obligatoire, redirection non suivie). `412`/`409` → rien écrit ; `401`/`403`/`404` → refus ; `423` (fichier ouvert dans Word ou extrait ; vu à l'envoi en P8c) → `Locked`, rien écrit ; réponse perdue ou inattendue → `Uncertain` (l'appelant relit, il ne renvoie jamais). Session supprimée si l'envoi n'a pas abouti. `ProbeSessionAsync` sert à `write-check`. |
| `GraphMessageMapper.cs` | Convertit un `chatMessage` Graph en `ThreadMessage` : texte sans balises HTML, type d'expéditeur strict (seule une personne du tenant du canal est « membre interne »), révision (date de modification **du texte** `lastEditedDateTime` + empreinte du texte ; pas `etag` ni `lastModifiedDateTime`, qui changent aussi pour une réaction ou quand Teams attache un plan de progression, ADR 0011), suppression. |
| `IGraphTokenSource.cs` | Fournit le jeton. L'hôte l'implémente avec le fournisseur de jeton du SDK Teams (mêmes identifiants que le bot). |

**Ne fait jamais :** lister un canal, un dossier ou une bibliothèque ; chercher un fichier (son identifiant vient de la configuration) ; lire un fil que la liste autorisée n'a pas accepté (c'est l'appelant qui l'applique **avant**) ; journaliser un texte, un jeton, un octet de fichier ou une réponse de Graph.

| Phase | Contenu |
|---|---|
| P4 | Lecture d'un fil (racine + réponses), budget, `Retry-After`, raisons d'échec. |
| P6 | Lecture du fichier Word du plan (`Files.SelectedOperations.Selected`, rôle `read` sur ce seul fichier, ADR 0010). |
| P8a | Écriture du fichier par session d'envoi gardée (`If-Match`), relecture d'une issue incertaine, numéro de version (ADR 0005 et 0012). Prouvé hors ligne ; preuve sur le tenant après l'octroi du rôle `write` (P8c). |

Dépend de : `Contracts`. Aucun SDK : `HttpClient` et `System.Text.Json` suffisent. N'utilise jamais un autre module (vérifié par `ArchitectureTests`).
