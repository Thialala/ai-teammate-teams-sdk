# Module PlanDocument

**Rôle :** lire le tableau **Champ | Valeur** du document Word avec Open XML SDK (version et identité du fichier incluses), et plus tard écrire les cellules approuvées en une seule révision.

**Ne fait jamais :** agir sans proposition approuvée ; accepter un tableau ambigu, des clés dupliquées ou une édition risquée ; toucher à autre chose que les cellules de valeur approuvées.

| Phase | Contenu prévu |
|---|---|
| P2 | Lecteur Open XML sur fichier local, rejet des cas ambigus |
| P6 | Lecture via Graph (accès `read` sur le seul fichier) |
| P8 | Remplacement contrôlé (garde de concurrence prouvée, sinon proposition seule) |

Dépend de : `Contracts`, `DocumentFormat.OpenXml`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`). Seul dossier autorisé à utiliser Open XML.
