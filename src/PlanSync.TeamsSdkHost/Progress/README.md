# Module Progress

**Rôle :** les trois étapes de progression que Teams affiche sous une mention (plans et étapes, préversion publique), au-dessus de l'API expérimentale du SDK, avec **un seul** repli : lister les mêmes étapes dans la réponse si l'indicateur natif n'est pas disponible.

**Ne fait jamais :** afficher une étape qui ne correspond pas à un vrai travail ; laisser un plan sans clôture ; republier ou réessayer après un `409 PlanConflict` (bouton Stop) ; remplacer l'indicateur par trois messages.

| Étape (identifiant stable) | Titre affiché | Travail réel couvert |
|---|---|---|
| `read-plan` | Checked the launch plan | téléchargement et lecture du tableau du plan |
| `compare` | Compared it with the conversation | extraction, puis vérification typée en C# |
| `prepare` | Prepared suggested updates | enregistrement de la proposition, dernière relecture du fil, réponse |

| Fichier | Rôle |
|---|---|
| `DecisionProgress.cs` | Le cycle de vie, **sans SDK** : `BeginAsync` (première étape active, les deux autres annoncées), `AdvanceAsync` (l'étape terminée passe à `Completed`, la suivante à `Active`, version +1 pour chaque étape modifiée, un envoi à la fois), puis **une seule** fin : `CompleteAsync` (la réponse clôt le plan), `EndSilentlyAsync` (rien à dire) ou `EndWithErrorAsync` (erreur). Stop → `false` : le flux s'arrête. Autre échec de l'indicateur → on le ferme si possible et on continue **sans** lui (`Degraded`) ; `ListedSteps` donne alors les étapes terminées, que la carte de proposition affiche (P8). |
| `SdkProgressPlan.cs` | `IProgressPlan` sur `Microsoft.Teams.Apps.Plan`. Seul fichier avec `#pragma warning disable ExperimentalTeamsPlan`. `FromContext` crée le plan **dans le tour**, vérifie que sa route appartient au canal validé et répond au message déclencheur, puis le reconstruit **sans** liaison de fil de conversation privée (`replyChain`). Traduit `PlanConflictException` en `ProgressStoppedException`. Depuis P8, la réponse qui clôt le plan peut être une carte ; si Teams la refuse (`400`), `ProgressCardRefusedException` : le flux clôt le plan en texte et publie la carte par le transport du fil. |
| `UnavailableProgressPlan.cs` | Un plan qui refuse tout (`NotSupportedException`) : indicateur désactivé (`PlanSync:NativeProgressEnabled=false`) ou route non fiable. Le flux passe alors en mode dégradé. |

Dépend de : `Contracts`, `Microsoft.Teams.Apps`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`). Décisions : ADR 0011.
