# ADR 0008 — Lecture RSC d'un fil, liste autorisée et identités (P4)

**Statut :** accepté. **Critère de P4 atteint sur le tenant de test, avec deux réserves** :
- prouvés : réception passive, lecture de la racine et des réponses, refus hors liste ;
- non prouvés : les refus côté Graph pour une équipe sans consentement et pour une autre identité (voir en bas).

## Contexte
Critère de P4 (guide, tableau des phases) : *réception passive, lecture du fil, refus hors consentement et hors liste*. Le prompt (P3–P5, items 3 à 5) ajoute :
- un manifeste limité à la portée `team` et au seul droit RSC `ChannelMessage.Read.Group` (type `Application`) ;
- la liste autorisée appliquée **avant** toute lecture Graph ;
- la lecture de la racine et des réponses prouvée **séparément** ;
- le refus pour une équipe non consentie et pour une autre identité ;
- la documentation des principaux réels.

P4 ne fait encore **aucune analyse** : il ne prouve que l'accès.

## Décisions

1. **Une vérification, pas encore le produit.** `Flow/ThreadReadCheck` traite chaque message livré dans cet ordre :

   | Étape | Si le message échoue | Appel Graph |
   |---|---|---|
   | 1. Liste autorisée (`ScopePolicy`) : tenant, équipe, canal, canal standard, expéditeur membre interne | compté `outOfScope.<raison>`, silence | **aucun** |
   | 2. @mention de cette application | compté `passive`, silence | **aucun** |
   | 3. Lecture du fil (racine + réponses) puis la même fenêtre autorisée qu'en P2 (`ThreadWindowBuilder` : 7 jours, 40 messages, 3 pages) | réponse « could not use this thread (<raison>) » | oui |

   La réponse ne contient que des **comptes** : *« PlanSync can read this thread through Microsoft Graph: N message(s) read, U usable. Nothing was analysed or stored. »*. La vérification est désactivée par défaut (`PlanSync:ThreadReadCheckEnabled=false`). Seul le profil `PlanSync-RscCheck` l'active, ce qu'un test garantit. Elle ne peut pas tourner en même temps que la sonde de P3 : l'hôte refuse alors de démarrer (code 3).

2. **La liste autorisée vient de la configuration, jamais du message.**
   - `PlanSync:Binding:TenantId`, `TeamId` et `ChannelId` sont stockés dans `dotnet user-secrets` (identifiants du tenant de test, hors dépôt).
   - Si une valeur manque, ou si le tenant n'est pas celui du bot (`AzureAd:TenantId`), l'hôte refuse de démarrer (code 3).
   - Comparaison : tenant et équipe sont des GUID, comparés sans tenir compte de la casse ; l'identifiant de canal (`19:…@thread.tacv2`) doit être **exact**.

3. **Réception passive distincte du traitement.**
   - Un message sans mention n'est que **compté** (`passive`), même si `PassiveProcessingEnabled` vaut `true`.
   - Le traitement reste « mention seule » en P4 (prompt, item 4).
   - Les compteurs ont des noms sans contenu, par exemple `passive=3, outOfScope.WrongChannel=1, mention.read=1`.

4. **Le contexte de confiance vient de l'Activity authentifiée** (`Teams/InboundMessageReader`). Chaque champ a une source fixe :

   | Champ | Source dans l'Activity |
   |---|---|
   | Tenant | `channelData.tenant.id` (sinon `conversation.tenantId`) |
   | Équipe | `channelData.team.aadGroupId`, le GUID attendu par Graph. **Pas** `team.id`, qui est un identifiant de conversation `19:…`. |
   | Canal | `channelData.channel.id` |
   | Racine du fil | `channelData.replyChain.id` (égal à l'identifiant du message lui-même pour un message racine) |
   | Adresse de service | `serviceUrl` |

   - `conversation.id` reste **opaque** : il n'est jamais découpé.
   - Il manque un élément ? Le message est rejeté avec une raison (`NoTeam`, `NoThreadRoot`…), sans repli.
   - Type d'expéditeur :
     - un identifiant `28:` est un bot ;
     - `userRole = guest` est un invité ;
     - un autre tenant, un anonyme ou l'absence d'`aadObjectId` est un externe ;
     - le reste est un membre interne.

5. **Lecteur Graph minimal** (`Graph/GraphThreadReader`, `HttpClient` sans SDK Graph) :
   - `GET /teams/{team}/channels/{channel}/messages/{root}`, puis `…/replies?$top=50`, en suivant `@odata.nextLink` dans le budget de pages.
   - Le jeton n'est **jamais** envoyé hors de `graph.microsoft.com` : un `nextLink` vers un autre hôte arrête la lecture.
   - Sur 429/503 avec un `Retry-After` de 5 s au plus : un seul nouvel essai ; sinon `Throttled`.
   - Les statuts deviennent des raisons sans contenu : `Unauthorized`, `Forbidden`, `NotFound`, `Throttled`, `PageBudgetExhausted`, `NoToken`, `Unexpected`. Jamais d'exception vers l'appelant.
   - `GraphMessageMapper` retire le HTML et applique la même règle d'expéditeur : seule une personne `aadUser` du tenant du canal est un membre interne.

6. **Jeton : l'identité du bot, via le SDK Teams.**
   - `BotGraphTokenSource` appelle `BotTokenProvider.GetAppTokenAsync("https://graph.microsoft.com/.default", tenantId)`.
   - Ce fournisseur utilise la même configuration Microsoft.Identity.Web (`AzureAd`) que la connexion au canal.
   - **Constat :** le SDK l'enregistre comme singleton **à clé** (`"AzureAd"`), pas comme service ordinaire. `GetService<BotTokenProvider>()` renvoie `null`, ce qui aurait cassé le démarrage. Un test (`SdkSurfaceTests`) verrouille la bonne résolution.
   - Le jeton est renvoyé sans le préfixe `Bearer` (documentation du SDK) ; c'est le lecteur qui l'ajoute.

7. **Commande d'opérateur `graph-check`.**
   - Elle lit **un** fil désigné en ligne de commande et affiche `root=read|not-read`, le nombre de réponses, la raison et le nombre de requêtes. Jamais de texte.
   - Elle n'applique **pas** la liste autorisée, volontairement : c'est ainsi qu'on prouve que **Graph lui-même** refuse une équipe non consentie ou une autre identité.
   - Une autre identité se teste en surchargeant, pour une seule exécution, `AzureAd__ClientId` et `AzureAd__ClientCredentials__0__ClientSecret` par des variables d'environnement.
   - Codes de sortie : 0 = fil complet, 4 = non lu, 3 = usage ou configuration.

8. **Le manifeste vit côté Teams.**
   - La CLI 3.1.0 le modifie (`teams app update --scopes team --web-app-info-id … --web-app-info-resource api://botid-…`, `teams app rsc set`, `teams app manifest update --remove …`) et le télécharge (`teams app manifest download`, `teams app package download`). Les pièges constatés sont dans `appPackage/README.md`.
   - `webApplicationInfo.resource` passe de `https://RscBasedStoreApp` (exemple de la documentation) à `api://botid-<botId>`, seule forme acceptée par la CLI. La documentation RSC précise que cette valeur est optionnelle et n'accorde aucun accès.
   - La CLI ajoute par défaut `"supportsChannelFeatures": "tier1"`, qui rend l'application **ajoutable** aux canaux privés et partagés. Nous l'avions retiré, puisque le pilote les exclut. Mais Teams a alors **refusé l'installation dès l'ouverture du lien**, avec le message *« Update your manifest to include supportsChannelFeatures=tier1… »*. La clé est donc remise (v1.0.4).
   - L'exclusion repose désormais sur deux garde-fous :
     - **la RSC** : elle ne s'étend à un canal privé ou partagé que si quelqu'un y ajoute explicitement l'application (documentation Teams) ;
     - **le code** : `ScopePolicy` rend `NotStandardChannel` avant tout appel Graph.
   - Une règle de test impose exactement `tier1` et interdit l'ancienne clé `supportedChannelTypes`.
   - `AppPackageTests` rejoue les règles du pilote sur le manifeste **réellement téléchargé** quand `PLANSYNC_ACTUAL_MANIFEST` désigne le fichier, gardé hors du dépôt.

## Principaux réels (prompt, item 5)

| Usage | Principal | Pilote local | Chemin sans secret (hébergé) | État |
|---|---|---|---|---|
| Déploiement : inscription, manifeste, RSC, package | Compte du développeur, session **déléguée** `teams login` | Session CLI interactive | Aucun : c'est une action humaine ponctuelle. **Cette session n'existe pas en production** et l'hôte ne s'en sert jamais. | utilisé en P3 |
| Autorisation du canal (Socket Mode, réponses) | Application Entra du bot `PlanSync Ignite` (client id = `botId`) | Secret client dans `user-secrets` | Microsoft.Identity.Web : identité managée ou identifiant fédéré (`AzureAd:ClientCredentials:0:SourceType`), sans changer le code | prouvé avec secret (P3). Sans secret : **non démontrable en local** (ADR 0004). |
| Lectures Graph RSC | La **même** application : `webApplicationInfo.id` = `botId`, jeton **application** demandé pour le tenant du canal | Même secret | Même mécanisme que ci-dessus | à prouver sur le tenant (étapes ci-dessous) |
| Accès au modèle (P6) | Identité de l'hôte : votre compte via `AzureCliCredential` en local ; identité managée avec rôle d'inférence sur le projet Foundry une fois hébergé | `az login` fait par vous | Identité managée | non démarré, appel réel soumis à votre accord |
| Fichier Word choisi (P6–P8) | Application avec `Files.SelectedOperations.Selected` et une attribution sur le **seul** fichier | À décider en P6 | Identité managée ou fédérée | non démarré (ADR 0005) |

Règles qui en découlent :
- L'identité d'exécution n'a **pas** la RSC par principe. La RSC est accordée à l'application `webApplicationInfo.id`, équipe par équipe, par le propriétaire. On le prouve par une lecture réussie dans l'équipe consentie **et** un refus ailleurs.
- Un clic sur une carte (`Action.Execute`) apporte l'identité de la **personne** qui clique, pas un jeton Graph.
- La session `teams login` du développeur n'est jamais une dépendance d'exécution.

## Preuves obtenues sur le tenant de test

| Étape | Résultat |
|---|---|
| 1. Manifeste de départ (téléchargé hors dépôt) | Version 1.0.0, portées `personal`, `team`, `groupChat`, aucun `webApplicationInfo`, aucune RSC, `supportsChannelFeatures: tier1`. |
| 1. Mise à niveau par la CLI (13/12/2026) | `app update` (portée `team`, `webApplicationInfo`, nom long, descriptions), `app rsc set`, puis `manifest update --remove supportsChannelFeatures` (après un `--dry-run` qui ne montrait que ce retrait). Version 1.0.3 ; la CLI incrémente la version à chaque modification. |
| 1. Vérification du manifeste réel | `AppPackageTests` sur le manifeste téléchargé : **6/6**. Portée `team` seule, un droit RSC unique `ChannelMessage.Read.Group` (`Application`), `webApplicationInfo.id` = `botId`, aucun droit `.All`, d'envoi ou de membres. Package : `color.png` 192×192, `outline.png` 32×32, manifeste du ZIP identique au manifeste téléchargé. |
| 2. Mise à niveau dans l'équipe | Pas de bouton « Mettre à jour » (`needsReinstall`). Après désinstallation, la réinstallation par lien échoue **dès l'ouverture**, avec le message *« Update your manifest to include supportsChannelFeatures=tier1 to enable support for your app across all channel types »*. |
| 2. Correction | `manifest update --set-json supportsChannelFeatures="tier1"` (après un `--dry-run` qui ne montrait que cet ajout) : version **1.0.4**. Règles rejouées sur le manifeste réel : **6/6**. |
| 2. Réinstallation | Réussie par le lien d'installation. **Aucune demande de droit affichée** par Teams. Le consentement est pourtant effectif : voir la ligne suivante (livraison passive) et les lectures Graph. |
| 3. `PlanSync-RscCheck` (13/12/2026), message **sans** mention dans le canal pilote | `PassiveCounted (InScope)`, `passive=1` : aucune réponse, aucun appel Graph. Teams ne livre ce message que si l'application a la RSC : **livraison passive prouvée**. |
| 3. @mention dans un **nouveau message racine** du canal pilote | `ThreadRead (read=1, usable=1)` : la **racine** est lue par Graph avec le jeton application du bot. Réponse dans le fil avec les comptes. |
| 3. @mention dans une **réponse** du même fil | `ThreadRead (read=3, usable=2)` : racine, réponse de PlanSync et réponse de l'utilisateur. Les **réponses** sont lues, et celle du bot est exclue de la fenêtre exploitable. |
| 3. @mention dans un **autre canal standard** de l'équipe | `OutOfScope (WrongChannel)` : aucune réponse. Le chemin de code s'arrête avant le lecteur Graph (0 requête prouvée par `RscReadTests`). |
| 3. Contenu des journaux | Codes, compteurs et identifiant d'activité des mentions seulement : ni texte, ni auteur, ni jeton. |
| 4a. `graph-check` sur le fil pilote, identité du bot | `root=read replies=3 complete=True issue=none graphRequests=2`, code 0 : la racine et les réponses sont lues **séparément** (une requête chacune). |
| 4a. Bug trouvé en route | `graph-check` plantait à la construction de l'hôte, sans aucun appel réseau. En `Development`, .NET valide toutes les dépendances, et `AddTeamsBotApplication` **sans** `UseSocketMode()` exige un hôte web ASP.NET Core (routage). Correction : `SocketHost.AddSocketTeams` est partagé par l'hôte et `graph-check`. `SdkSurfaceTests` construit désormais l'hôte comme en vrai ; ce test échoue si on retire `UseSocketMode()`. |

## Ce qui n'est PAS prouvé (à ce stade)
- Les refus **côté Graph**. Ces deux étapes ont été sautées, faute d'équipe sans PlanSync ou d'autre identité disponible, et `graph-check` est prêt pour les deux (guide P4, §6) :
  - **4b**, une équipe sans consentement : `Forbidden` attendu ;
  - **4c**, une autre identité : `Forbidden` attendu.

  Le refus **hors liste** (autre canal), lui, est prouvé en réel.
- **Pas de dialogue de consentement affiché** à la réinstallation. Le consentement est effectif, puisque la livraison passive et les lectures fonctionnent, mais le parcours de consentement du propriétaire n'a pas été observé.
- **Invités B2B** : dans Graph, un invité du tenant hôte peut apparaître comme `aadUser` du même tenant. Côté Activity, `userRole = guest` le repère. L'équipe de test n'a pas d'invité.
- **Canaux privés ou partagés** : détectés par `channelData.channel.type`. Si Teams omet ce champ, le canal est traité comme standard, mais il ne passerait de toute façon pas la liste autorisée.
- **API protégées Teams** : la documentation n'exige pas de formulaire pour une lecture RSC d'un fil ; à confirmer par la lecture réelle.
- Le droit de **montrer** des messages ou des valeurs du plan à l'audience du fil (guide §4, vérification 3) : P4 n'affiche que des comptes ; ce point est traité en P6.
