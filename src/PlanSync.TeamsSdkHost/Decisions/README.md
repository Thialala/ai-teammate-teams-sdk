# Module Decisions

**Rôle :** transformer un fil autorisé en **changements vérifiés**. Le modèle (ou un extracteur à règles hors ligne) **propose des candidats** ; le C# les **vérifie** et les compare au plan.

**Ne fait jamais :** lire ou écrire le document ; avoir un outil, une mémoire ou un droit d'écriture ; recevoir les **valeurs** du plan (seulement ses libellés) ; faire confiance à une réponse du modèle qui s'écarte du contrat.

| Fichier | Rôle |
|---|---|
| `ExtractionContract.cs` | Charge `benchmark/extraction.json` (consignes, schéma, réglages). L'**empreinte** SHA-256 change si l'un d'eux change. Construit l'entrée du modèle : libellés + messages `{id, auteur pseudonymisé, texte}`. |
| `ModelOutputParser.cs` | Parseur **strict** de la réponse : tout écart au contrat (champ en trop, statut inconnu, JSON invalide) est refusé. |
| `MafDecisionExtractor.cs` | Extracteur Microsoft Agent Framework : un `ChatClientAgent` sans outil ni session, appelé par `IChatClient`. Testé avec un **faux** client. |
| `FoundryAgentFactory.cs` | Crée l'agent Foundry. **Refuse** tant que `LiveModelEnabled` est faux ou que l'endpoint / le déploiement manquent. Aucun appel réel n'a été fait. |
| `RuleBasedExtractor.cs` | Extracteur **déterministe** (phrases, mots de décision, retraits). **Contrefaçon de test façonnée sur la recette, pas une mesure de qualité d'un modèle.** |
| `DecisionAnalyzer.cs` | Cœur de la vérification : champ connu, sources existantes, valeur lisible, valeur **présente dans les sources citées**, année jamais inventée, retrait (un retrait qui ne cite que la décision : abstention), conflit (y compris deux années différentes), valeur égale au plan. Produit les `PlanChange`. |
| `PlanValues.cs` | Dates, nombres (chiffres ou mots), texte : lecture et égalité, par C#. |
| `ChangeSetKey.cs` | Clé canonique d'un ensemble de changements (valeurs + version du plan, pas l'ordre) : sert à ne proposer qu'**une fois**. |

Limite connue : le contrôle de support est « la valeur apparaît dans une source citée » (dates et nombres par sens, texte en **mots entiers**). C'est nécessaire, pas suffisant : la qualité de l'extraction se mesure en mode `live-model` (non exécuté, accord requis).

| Phase | État |
|---|---|
| P2 | ✅ Tout ce qui précède, hors ligne. |
| P6 | Premier appel réel au modèle, sur votre accord explicite. |

Dépend de : `Contracts`, Microsoft Agent Framework, `Microsoft.Extensions.AI`, Foundry (préversion), Azure.Identity. N'utilise jamais un autre module, ni le SDK Teams, ni Open XML (vérifié par `ArchitectureTests`).
