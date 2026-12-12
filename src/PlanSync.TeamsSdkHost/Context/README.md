# Module Context

**Rôle :** décider **si** un message est traité et **ce que l'analyse a le droit de voir** : la fenêtre autorisée d'**un seul fil** (la racine et ses réponses, budget 7 jours / 40 messages / 3 pages).

**Ne fait jamais :** lister un canal ; lire un autre fil ; lire un canal hors liste ; affirmer qu'il a tout le contexte quand la fenêtre est incomplète (dans ce cas : abstention).

| Fichier | Rôle |
|---|---|
| `ScopePolicy.cs` | Liste autorisée tenant / équipe / canal, canal standard seulement, expéditeur membre interne. Évaluée **avant** toute lecture : un message hors périmètre coûte 0 appel Graph et 0 appel modèle. |
| `TriggerPolicy.cs` | Une mention déclenche toujours ; sans mention, il faut `RequireMention=false` **et** `PassiveProcessingEnabled=true` (tous deux sûrs par défaut). |
| `ThreadWindowBuilder.cs` | Transforme la lecture brute en « fenêtre autorisée » : ordre chronologique, retire messages supprimés / non membres / trop anciens. **Abstention** si : lecture incomplète, trop de messages, identifiants dupliqués, pas exactement une racine, racine supprimée, message déclencheur absent, deux messages au même instant. |

C'est la **frontière de confidentialité** de l'application : seul le texte de cette fenêtre peut atteindre l'extracteur.

| Phase | État |
|---|---|
| P2 | ✅ Politiques et fenêtre, testées avec un faux lecteur (`IThreadReader`). |
| P4 | Lecteur Graph réel (jeton application de l'identité consentie RSC). |

Dépend de : `Contracts` seulement. N'utilise jamais un autre module ni aucun SDK (vérifié par `ArchitectureTests`).
