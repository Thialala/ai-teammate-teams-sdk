# Module Graph

**Rôle :** tous les appels HTTP à Microsoft Graph, avec l'identité **application** du bot (celle qui a reçu le consentement RSC du propriétaire de l'équipe).

| Fichier | Ce qu'il fait |
|---|---|
| `GraphThreadReader.cs` | Lit **un** fil : la racine (`GET …/messages/{root}`), puis les réponses page par page (`GET …/messages/{root}/replies`), dans un budget de pages. Attend une fois si Graph répond 429/503 avec un `Retry-After` court. N'envoie jamais le jeton hors de `graph.microsoft.com`. Renvoie une raison **sans contenu** (`ThreadReadIssue`) au lieu de lever une exception. |
| `GraphMessageMapper.cs` | Convertit un `chatMessage` Graph en `ThreadMessage` : texte sans balises HTML, type d'expéditeur strict (seule une personne du tenant du canal est « membre interne »), révision (etag + date de modification), suppression. |
| `IGraphTokenSource.cs` | Fournit le jeton. L'hôte l'implémente avec le fournisseur de jeton du SDK Teams (mêmes identifiants que le bot). |

**Ne fait jamais :** lister un canal ; lire un fil que la liste autorisée n'a pas accepté (c'est l'appelant qui l'applique **avant**) ; journaliser un texte, un jeton ou une réponse de Graph.

| Phase | Contenu |
|---|---|
| P4 | Lecture d'un fil (racine + réponses), budget, `Retry-After`, raisons d'échec. |
| P6 / P8 | Lecture puis écriture du fichier Word du plan (`Files.SelectedOperations.Selected`, ADR 0005). |

Dépend de : `Contracts`. Aucun SDK : `HttpClient` et `System.Text.Json` suffisent. N'utilise jamais un autre module (vérifié par `ArchitectureTests`).
