# Module PlanDocument

**Rôle :** lire le tableau **Champ | Valeur** du document Word avec Open XML SDK, et écrire les cellules approuvées **en une seule révision, tout ou rien**.

**Ne fait jamais :** agir sans proposition approuvée ; deviner quand le tableau est ambigu ; toucher à autre chose que les cellules de valeur approuvées ; mettre une valeur du plan dans un message d'exception (les journaux ne fuient rien).

| Fichier | Rôle |
|---|---|
| `PlanTable.cs` | Trouve **le** tableau Champ \| Valeur et en lit les lignes. Refuse : aucun tableau, deux tableaux candidats, cellules fusionnées, lignes qui n'ont pas deux cellules, révisions suivies, clés vides ou dupliquées. |
| `PlanTableReader.cs` | Lecture complète d'un fichier (octets + identité + version → `PlanDocumentSnapshot` : champs, version). La version vient du téléchargement, pas du document. |
| `PlanTableWriter.cs` | Écriture : vérifie que la valeur actuelle est bien celle **attendue** (sinon le fichier a été modifié à la main : refus), puis remplace. N'accepte que du texte simple dans **un** paragraphe ; fusionne des « runs » identiques ; le premier run garde sa mise en forme. |

| Phase | État |
|---|---|
| P2 | ✅ Lecteur et écrivain sur octets (testés sur la fixture : 2 cellules changent, rien d'autre ; l'inverse restaure le fichier). |
| P6 | Lecture via Graph (accès `read` sur le seul fichier). |
| P8 | Écriture réelle par Graph (garde de concurrence côté service prouvée, sinon proposition seule : ADR 0005). |

Dépend de : `Contracts`, `DocumentFormat.OpenXml`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`). Seul dossier autorisé à utiliser Open XML.
