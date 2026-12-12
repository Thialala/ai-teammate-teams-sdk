# Module Context

**Rôle :** fournir la fenêtre autorisée d'**un seul fil** : la racine et ses réponses, lues via Graph avec un budget (7 jours, 40 messages, 3 pages) et en respectant `Retry-After`. Applique aussi la liste autorisée tenant / équipe / canal **avant** toute lecture.

**Ne fait jamais :** lister un canal ; lire un autre fil ; lire un canal hors liste ; affirmer qu'il a tout le contexte quand la fenêtre est incomplète (dans ce cas : abstention).

| Phase | Contenu prévu |
|---|---|
| P2 | Politique de périmètre (`ScopePolicy`) et fenêtre de messages hors ligne (faux lecteur) |
| P4 | Lecteur Graph réel (jeton application de l'identité consentie RSC) |

Dépend de : `Contracts` seulement. N'utilise jamais un autre module ni aucun SDK (vérifié par `ArchitectureTests`).
