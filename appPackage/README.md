# appPackage : manifeste de référence

`manifest.reference.json` décrit ce que le manifeste Teams de **PlanSync Ignite** doit contenir. Ce n'est **pas** la source d'autorité : avec la Teams CLI 3.1.0, le manifeste vit côté Teams et se modifie avec `teams app manifest update`, `teams app rsc set` et `teams app update --scopes`. Le ZIP s'obtient avec `teams app package download` (la CLI n'offre pas de commande qui fabrique un ZIP à partir d'un manifeste local).

Rôle de ce dossier :

1. **Référence de conformité.** Les tests (`AppPackageTests`) vérifient que le manifeste de référence respecte les règles du pilote :
   - portée `team` uniquement (pas de chat, pas de Copilot personnel) ;
   - un seul droit RSC : `ChannelMessage.Read.Group` de type `Application` ;
   - aucun droit `.All`, d'envoi ou de gestion des membres ;
   - `webApplicationInfo.id` identique à `bots[0].botId` (liaison d'identité).
2. **Contrôle d'écart (P4).** Après création de l'application, on téléchargera le manifeste réel et on le comparera à cette référence avant toute installation.
3. **Icônes (P4).** `color.png` (192×192) et `outline.png` (32×32) seront ajoutées en P4, avec le package.

Les valeurs `{{APP_ID}}` et `{{BOT_ID}}` sont des **marqueurs** : elles seront remplacées par les identifiants générés lors de la création de l'inscription (P3, avec votre approbation). Aucun identifiant réel n'est stocké ici.
