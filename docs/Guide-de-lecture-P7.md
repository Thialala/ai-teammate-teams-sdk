# Guide de lecture — ce qui a été construit en P7

*Version du 14/12/2026. Ce guide décrit ce qui existe dans le dépôt après P7 (étapes de progression sur une mention). Lisez d'abord [`Guide-de-lecture-P6.md`](./Guide-de-lecture-P6.md) (proposition sur mention). Décisions : [`adr/0011-progress-steps.md`](./adr/0011-progress-steps.md).*

## 1. Où on en est, honnêtement

| Prouvé hors ligne (tests) | Prouvé sur le tenant (13 et 14/12/2026) |
|---|---|
| Sur une mention : départ, trois mises à jour, puis la réponse qui clôt le plan ; versions +1 à chaque changement | L'indicateur sous la mention dans un **canal**, les trois étapes, « Completed steps » sous la réponse (Teams en français : « Raisonnement pendant 6 secondes ») |
| Chaque étape affichée correspond au travail en cours (compteurs du fil, du plan et du modèle au moment de chaque appel) | La réponse du plan arrive **dans le fil**, comme celle de P6 |
| Fil B, plan illisible, erreur inattendue : l'indicateur est **toujours** fermé (`Stop` ou `Error`) | Fil B : l'indicateur disparaît sans message |
| Stop à chacun des cinq moments : rien publié, plus aucun appel, proposition invalidée | Le vrai bouton Stop : `409 PlanConflict` à la mise à jour suivante, rien publié |
| Indicateur refusé, en échec ou désactivé : **une** réponse qui liste les étapes | Le repli dans un vrai fil : un seul message avec « Steps: ✓ … » |
| Une réaction ou un plan attaché n'est pas une modification ; une valeur ne peut devenir ni lien, ni HTML, ni formule | Lignes séparées et aucune barre oblique visible, par le plan **et** par le transport du fil |

Pas encore prouvé : la visibilité pour un **second utilisateur** (pas de second compte pour l'instant).

411 tests passent, dont 24 dans `ProgressTests`. L'API de plan est **expérimentale** dans le SDK et la fonctionnalité est en **préversion** dans Teams.

**Ce que la preuve réelle a appris (deux correctifs, ADR 0011, décisions 10 et 11) :**
1. Teams **modifie le message de la mention** quand il y attache le plan (`etag` et `lastModifiedDateTime` changent ; le texte et `lastEditedDateTime`, non). Notre relecture d'avant la réponse croyait le fil modifié et se taisait. La révision d'un message ne reflète plus que ses mots (`GraphMessageMapper.Revision`). Sans cela, en P8, un simple 👍 aurait annulé une proposition.
2. Sans `textFormat`, Teams fusionne les lignes et interprète liens et HTML. La réponse part désormais en **Markdown étendu**, une ligne par paragraphe, toute la ponctuation échappée (`ReplyPayload.ForTeams`).

## 2. Le chemin d'une @mention, avec les étapes

```
Activity Teams (Socket Mode)
  └─ ThreadDecisionHandler              DANS LE TOUR :
       └─ ThreadDecisionRunner.Admit
            1. ScopePolicy, TriggerPolicy   hors liste ou sans mention → rien, aucun plan créé
            2. CreateProgress               SdkProgressPlan.FromContext(context, message)
                                              route vérifiée (canal validé, message déclencheur)
                                              sinon UnavailableProgressPlan → repli
            3. ThreadWorkQueue              mise en file pour CE fil ; le handler rend la main

  ThreadWorkQueue                       EN ARRIÈRE-PLAN :
       └─ ThreadDecisionFlow.HandleAsync
            4. lecture du fil               illisible → abstention, AUCUN indicateur
            5. steps.BeginAsync             ▶ Checked the launch plan (active), les deux autres annoncées
               lecture du plan              illisible → steps.EndWithErrorAsync
            6. steps.AdvanceAsync           ✓ Checked…  ▶ Compared it with the conversation
               extraction + vérification C#
               conflit / aucune différence  → steps.EndSilentlyAsync (l'indicateur disparaît)
            7. steps.AdvanceAsync           ✓ Compared…  ▶ Prepared suggested updates
               proposition enregistrée
               relecture du fil             a bougé → steps.EndSilentlyAsync
            8. steps.AdvanceAsync           ✓ Prepared suggested updates
            9. steps.CompleteAsync(réponse) la réponse clôt le plan ; Teams ajoute « Completed steps »
               (repli : transport du fil, réponse + « Steps: ✓ … » dans le MÊME message)
       └─ journal : "[pilot] Thread <tag>: Proposal (Proposed), changes=2, progress=Completed, 3.1 s. Counters: …"

  Stop pressé dans Teams → l'appel suivant reçoit 409 → ProgressStoppedException
       → plus aucun appel, rien publié, proposition invalidée → "Silent (StoppedByUser), progress=StoppedByUser"
```

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Contracts/Transport.cs` | `IProgressPlan` (départ, mises à jour, arrêt, erreur, réponse finale qui renvoie l'identifiant du message), `ProgressStep`, `StepState`, `ProgressStoppedException`. |
| 2 | `Progress/DecisionProgress.cs` | **Le cœur de P7** : les trois étapes, les versions, une seule fin, Stop, le mode dégradé et `WithStepsIfDegraded`. Aucun SDK. |
| 3 | `Flow/ThreadDecisionFlow.cs` | Où chaque étape commence et finit par rapport au vrai travail ; `catch when (steps.IsShowing)` pour ne jamais laisser l'indicateur orphelin. |
| 4 | `Progress/SdkProgressPlan.cs` | Le seul fichier qui touche l'API expérimentale : `FromContext`, `RouteProblem`, `ToSdk`, `GuardAsync`. |
| 5 | `Progress/UnavailableProgressPlan.cs` | Le déclencheur du repli. |
| 6 | `Flow/ThreadDecisionRunner.cs`, `ThreadDecisionHandler.cs` | Le plan est créé dans le tour, seulement pour un message qui sera analysé ; `progress=` dans le journal. |
| 7 | `Contracts/PlanSyncOptions.cs`, `SocketHost.cs` | `NativeProgressEnabled` et le mode annoncé au démarrage. |
| 8 | `tests/PlanSync.Tests/Support/RecordingProgressPlan.cs` | Le faux plan : il enregistre chaque appel (`start read-plan:Active:1 …`) et peut simuler un Stop ou une panne au n-ième appel. |
| 9 | `tests/PlanSync.Tests/ProgressTests.cs` | Les 24 tests de P7. |
| 10 | `Graph/GraphMessageMapper.cs` (`Revision`), `Contracts/Transport.cs` (`ReplyPayload.ForTeams`) | Les deux correctifs issus de la preuve réelle : ce qui compte comme une modification d'un message, et le texte tel que Teams doit le recevoir. |

## 4. Pourquoi ces choix (en une ligne chacun)

- **L'indicateur démarre après la lecture du fil** : un fil illisible ne montre rien, et le nombre d'appels Graph reste celui de P6.
- **Une étape = un vrai travail, sans attente ajoutée** : une étape affichée sans travail serait un mensonge ; si c'est rapide, l'indicateur l'est aussi.
- **`DecisionProgress` tient les versions** : le flux ne peut pas se tromper de version ou envoyer deux mises à jour en même temps.
- **Stop = fin, sans republication** : la personne a demandé d'arrêter ; publier autrement irait contre sa demande.
- **Réponse finale en échec = rien republié** : l'échec peut arriver après l'affichage ; republier risquerait un doublon.
- **Un seul repli, dans la réponse** : jamais trois messages, aucun service en plus. En P8, les étapes iront dans la carte.
- **Plan reconstruit sans `replyChain`** : cette liaison est propre aux conversations privées ; le prompt l'interdit pour un canal.
- **Route vérifiée avant usage** : le plan ne doit s'afficher que sous le message déclencheur, dans le canal validé.
- **Pas d'indicateur sans mention** : en mode passif (P9), rien ne doit devenir visible avant qu'un contrôle silencieux ait trouvé une différence.
- **Révision = les mots du message** : Teams modifie un message pour une réaction ou un plan attaché ; seul un changement de texte peut rendre une proposition fausse.
- **Markdown étendu, tout échappé** : des paragraphes lisibles, et aucune valeur venue du fil ne peut devenir un lien ou du HTML dans la réponse de PlanSync.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P7 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ProgressTests"
```

Pour voir un garde-fou fonctionner, supprimez dans `ThreadDecisionFlow.HandleAsync` la ligne `await steps.EndWithErrorAsync();` du `catch when (steps.IsShowing)` : le test `An_unexpected_error_never_leaves_the_indicator_orphaned` échoue. Remettez la ligne ensuite.

Pour lire la séquence exacte des appels, regardez le test `A_mention_shows_three_steps_and_the_proposal_closes_the_plan` : chaque ligne attendue (`start read-plan:Active:1 compare:Proposed:1 prepare:Proposed:1`, puis `update …`, puis `complete …`) est un appel au plan.

## 6. Preuve réelle (faite les 13 et 14/12/2026)

Le détail (journaux, réponse `409` de Teams, observations, retour arrière) est dans l'ADR 0011, section « Preuve réelle ». Pour la refaire, avec le fichier, le canal et les fils de P6, démarrez l'hôte **avant** de poster (le Socket Mode ne relivre jamais un message envoyé pendant qu'il est arrêté) :

```powershell
dotnet build PlanSync.slnx
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Socket --no-build
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-LiveModel --no-build
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-ProgressFallback --no-build
```

Message : une réponse dans le fil, avec la mention **choisie dans la liste** (une mention collée en texte arrive comme `NotTriggered`) : « @PlanSync Ignite please check this thread against the launch plan. »

| Étape | Profil | Fil | Vu dans Teams | Journal |
|---|---|---|---|---|
| 1 | `PlanSync-Socket` | A | indicateur sous la mention, trois étapes, réponse dans le fil, sur trois lignes, avec « Completed steps » | `Proposal (Proposed), changes=2, progress=Completed` (9,7 à 9,8 s) |
| 2 | `PlanSync-Socket` | B | indicateur bref, puis rien | `Silent (NoDifference), progress=Stopped` (5,6 s) |
| 3 | `PlanSync-LiveModel` | A : déplier l'indicateur, puis **Stop** | indicateur arrêté, aucune réponse | `Silent (StoppedByUser), progress=StoppedByUser` (8,8 s) |
| 4 | `PlanSync-ProgressFallback` | A | pas d'indicateur, un seul message, lignes séparées, « Steps: » et trois « ✓ … » | `Proposal (Proposed), changes=2, progress=Degraded (NotSupportedException)` (5,9 à 7,3 s) |

Le bouton Stop n'est visible qu'une fois l'indicateur **déplié** : avec ~8 s de traitement, il faut cliquer vite.

Retour arrière : le profil `PlanSync-ProgressFallback` (ou `PlanSync__NativeProgressEnabled=false`) supprime tout appel à l'API expérimentale.

## 7. Vocabulaire

- **Plan (Teams)** : l'indicateur de progression lié à **un** message utilisateur ; il contient des étapes et se termine explicitement.
- **Étape** : un identifiant stable, un titre, un état (`Proposed`, `Active`, `Completed`, `Blocked`, `Error`) et une version qui augmente à chaque changement.
- **« Completed steps »** : la liste repliée que Teams ajoute sous la réponse qui a clos le plan.
- **`409 PlanConflict`** : la réponse de Teams à un appel sur un plan arrêté par l'utilisateur (ou déjà terminé) ; ne jamais réessayer.
- **Mode dégradé** : l'indicateur natif n'est pas disponible ; le traitement continue et la réponse liste les étapes.
- **`replyChain`** : une liaison propre aux conversations privées, que l'on n'utilise pas dans un canal.
- **`lastEditedDateTime` / `lastModifiedDateTime`** (Graph) : le premier ne change qu'avec une modification du texte ; le second change aussi pour une réaction ou quand Teams attache un plan.
- **Markdown étendu** (`extendedmarkdown`) : le format de texte recommandé par Teams ; paragraphes, listes, tableaux, sans HTML arbitraire.
