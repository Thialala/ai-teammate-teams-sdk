# appPackage : manifeste de référence

`manifest.reference.json` décrit ce que le manifeste Teams de **PlanSync Ignite** doit contenir. Ce n'est **pas** la source d'autorité : avec la Teams CLI 3.1.0, le manifeste vit côté Teams et se modifie avec `teams app manifest update`, `teams app rsc set` et `teams app update --scopes`. Le ZIP s'obtient avec `teams app package download` (la CLI n'offre pas de commande qui fabrique un ZIP à partir d'un manifeste local).

Rôle de ce dossier :

1. **Référence de conformité.** Les tests (`AppPackageTests`) vérifient que le manifeste de référence respecte les règles du pilote :
   - portée `team` uniquement (pas de chat, pas de Copilot personnel) ;
   - un seul droit RSC : `ChannelMessage.Read.Group` de type `Application` ;
   - aucun droit `.All`, d'envoi ou de gestion des membres ;
   - `webApplicationInfo.id` identique à `bots[0].botId` (liaison d'identité).
2. **Contrôle d'écart (P4).** Le manifeste réel se télécharge **hors du dépôt**, puis les mêmes tests le vérifient :

   ```powershell
   teams app manifest download <appId> "$env:TEMP\plansync-manifest.json"
   $env:PLANSYNC_ACTUAL_MANIFEST = "$env:TEMP\plansync-manifest.json"
   dotnet test PlanSync.slnx --filter "FullyQualifiedName~AppPackageTests"
   ```

   Commandes de mise à niveau (CLI 3.1.0, chacune soumise à votre accord). `teams app update` n'a pas de `--dry-run`.
   - `teams app update <appId> --scopes team --version 1.0.1 --web-app-info-id <botId> --web-app-info-resource https://RscBasedStoreApp`
   - `teams app rsc set <appId> --permissions ChannelMessage.Read.Group`
   - vérification : `teams app rsc list <appId>`, puis `teams app package download <appId> -o <dossier hors dépôt>`
3. **Icônes (P4).** On vérifie celles du package téléchargé : `color.png` en 192×192 et `outline.png` en 32×32.

Les valeurs `{{APP_ID}}` et `{{BOT_ID}}` sont des **marqueurs**. L'inscription réelle a été créée en P3 (ADR 0007), mais ses identifiants ne sont pas stockés ici.
