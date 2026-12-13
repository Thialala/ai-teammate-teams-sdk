# appPackage : manifeste de référence

`manifest.reference.json` décrit ce que le manifeste Teams de **PlanSync Ignite** doit contenir. Ce n'est **pas** la source d'autorité : avec la Teams CLI 3.1.0, le manifeste vit côté Teams et se modifie avec `teams app manifest update`, `teams app rsc set` et `teams app update --scopes`. Le ZIP s'obtient avec `teams app package download` (la CLI n'offre pas de commande qui fabrique un ZIP à partir d'un manifeste local).

Rôle de ce dossier :

1. **Référence de conformité.** Les tests (`AppPackageTests`) vérifient que le manifeste de référence respecte les règles du pilote :
   - portée `team` uniquement (pas de chat, pas de Copilot personnel) ;
   - un seul droit RSC : `ChannelMessage.Read.Group` de type `Application` ;
   - aucun droit `.All`, d'envoi ou de gestion des membres ;
   - `webApplicationInfo.id` identique à `bots[0].botId` (liaison d'identité) ;
   - `supportsChannelFeatures` exactement `tier1`, et jamais l'ancienne clé `supportedChannelTypes`. Teams refuse d'installer l'application sans `tier1`. L'exclusion des canaux privés et partagés est assurée par le code (`ScopePolicy`), voir ADR 0008.
2. **Contrôle d'écart (P4).** Le manifeste réel se télécharge **hors du dépôt**, puis les mêmes tests le vérifient :

   ```powershell
   teams app manifest download <appId> "$env:TEMP\plansync-manifest.json"
   $env:PLANSYNC_ACTUAL_MANIFEST = "$env:TEMP\plansync-manifest.json"
   dotnet test PlanSync.slnx --filter "FullyQualifiedName~AppPackageTests"
   ```

   Commandes de mise à niveau (CLI 3.1.0, chacune soumise à votre accord). Pièges constatés :
   - `teams app update` n'a pas de `--dry-run` ;
   - son option `--version` est interceptée par l'option globale de la CLI (elle affiche `3.1.0` et ne fait rien). Inutile de toute façon : chaque modification **incrémente la version d'elle-même** ;
   - la CLI exige une ressource `webApplicationInfo` en `api://…`. La documentation RSC précise que cette valeur est optionnelle et **n'accorde pas** l'accès : seul `webApplicationInfo.id` compte.

   Les commandes :
   - `teams app update <appId> --scopes team --web-app-info-id <botId> --web-app-info-resource api://botid-<botId>` (plus le nom long et les descriptions de la référence)
   - `teams app rsc set <appId> --permissions ChannelMessage.Read.Group`
   - **Ne pas retirer `supportsChannelFeatures: "tier1"`**, même si la CLI l'ajoute d'office. Sans cette clé, Teams refuse d'installer l'application, dès l'ouverture du lien (constaté le 13/12/2026). Pour l'ajouter : `teams app manifest update <appId> --set-json 'supportsChannelFeatures="tier1"' --dry-run`, puis la même commande avec `--json --yes` (avec `--json`, l'application réelle exige `--yes`).
   - vérification : `teams app rsc list <appId>`, puis `teams app package download <appId> -o <fichier .zip hors dépôt>` (`-o` attend un **fichier**, pas un dossier)
3. **Icônes (P4).** On vérifie celles du package téléchargé : `color.png` en 192×192 et `outline.png` en 32×32 (constaté le 13/12/2026).

Les valeurs `{{APP_ID}}` et `{{BOT_ID}}` sont des **marqueurs**. L'inscription réelle a été créée en P3 (ADR 0007), mais ses identifiants ne sont pas stockés ici.
