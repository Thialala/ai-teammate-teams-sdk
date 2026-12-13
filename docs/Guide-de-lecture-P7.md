# Guide de lecture — ce qui a été construit en P7

*Version du 13/12/2026. Ce guide décrit ce qui existe dans le dépôt après P7 (étapes de progression sur une mention). Lisez d'abord [`Guide-de-lecture-P6.md`](./Guide-de-lecture-P6.md) (proposition sur mention). Décisions : [`adr/0011-progress-steps.md`](./adr/0011-progress-steps.md).*

## 1. Où on en est, honnêtement

| Prouvé hors ligne (tests) | Pas encore prouvé sur le tenant |
|---|---|
| Sur une mention : départ, trois mises à jour, puis la réponse qui clôt le plan ; versions +1 à chaque changement | Que Teams affiche bien l'indicateur sous la mention dans un **canal**, et « Completed steps » sous la réponse |
| Chaque étape affichée correspond au travail en cours (compteurs du fil, du plan et du modèle au moment de chaque appel) | Que la réponse finale du plan arrive **dans le fil** (sous la racine), comme la réponse de P6 |
| Fil B, plan illisible, erreur inattendue : l'indicateur est **toujours** fermé (`Stop` ou `Error`) | Que l'indicateur disparaît sans message sur le fil B |
| Stop à chacun des cinq moments : rien publié, plus aucun appel, proposition invalidée | Le vrai bouton Stop de Teams (`409 PlanConflict`) |
| Indicateur refusé, en échec ou désactivé : **une** réponse qui liste les étapes | Le repli dans un vrai fil |
| Sans mention, fil illisible : **aucun** indicateur | Visibilité pour un second utilisateur (pas de second compte pour l'instant) |

408 tests passent, dont 24 dans `ProgressTests`. L'API de plan est **expérimentale** dans le SDK et la fonctionnalité est en **préversion** dans Teams : la preuve réelle dira ce qui marche vraiment dans un canal.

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

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P7 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ProgressTests"
```

Pour voir un garde-fou fonctionner, supprimez dans `ThreadDecisionFlow.HandleAsync` la ligne `await steps.EndWithErrorAsync();` du `catch when (steps.IsShowing)` : le test `An_unexpected_error_never_leaves_the_indicator_orphaned` échoue. Remettez la ligne ensuite.

Pour lire la séquence exacte des appels, regardez le test `A_mention_shows_three_steps_and_the_proposal_closes_the_plan` : chaque ligne attendue (`start read-plan:Active:1 compare:Proposed:1 prepare:Proposed:1`, puis `update …`, puis `complete …`) est un appel au plan.

## 6. Preuve réelle (à faire, sur votre accord)

Elle utilise le fichier, le canal et les fils de P6. Démarrez l'hôte **avant** de poster (le Socket Mode ne relivre jamais un message envoyé pendant qu'il est arrêté).

```powershell
dotnet build PlanSync.slnx
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Socket --no-build
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-LiveModel --no-build
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-ProgressFallback --no-build
```

| Étape | Profil | Message | Attendu dans Teams | Attendu dans le journal |
|---|---|---|---|---|
| 1 | `PlanSync-Socket` | nouveau fil A + mention | indicateur sous la mention, trois étapes, réponse sous la racine avec « Completed steps » | `progress=Completed` |
| 2 | `PlanSync-Socket` | nouveau fil B + mention | indicateur bref, puis rien | `Silent (NoDifference)`, `progress=Stopped` |
| 3 | `PlanSync-LiveModel` | nouveau fil A + mention, **Stop** pressé pendant les étapes | indicateur arrêté, aucune réponse | `Silent (StoppedByUser)`, `progress=StoppedByUser` |
| 4 | `PlanSync-ProgressFallback` | nouveau fil A + mention | pas d'indicateur, une seule réponse qui se termine par « Steps: ✓ … » | `progress=Degraded (NotSupportedException)` |

Retour arrière : le profil `PlanSync-ProgressFallback` (ou `PlanSync__NativeProgressEnabled=false`) supprime tout appel à l'API expérimentale.

## 7. Vocabulaire

- **Plan (Teams)** : l'indicateur de progression lié à **un** message utilisateur ; il contient des étapes et se termine explicitement.
- **Étape** : un identifiant stable, un titre, un état (`Proposed`, `Active`, `Completed`, `Blocked`, `Error`) et une version qui augmente à chaque changement.
- **« Completed steps »** : la liste repliée que Teams ajoute sous la réponse qui a clos le plan.
- **`409 PlanConflict`** : la réponse de Teams à un appel sur un plan arrêté par l'utilisateur (ou déjà terminé) ; ne jamais réessayer.
- **Mode dégradé** : l'indicateur natif n'est pas disponible ; le traitement continue et la réponse liste les étapes.
- **`replyChain`** : une liaison propre aux conversations privées, que l'on n'utilise pas dans un canal.
