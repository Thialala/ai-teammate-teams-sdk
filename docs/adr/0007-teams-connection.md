# ADR 0007 — Connexion Teams en Socket Mode (P3)

**Statut :** accepté. **Critère de P3 atteint** sur le tenant de test : réponse visible dans un fil Teams, échec d'authentification testé et journalisé sans contenu. Restent non prouvés : la reconnexion automatique après une coupure réseau et la déduplication sur une vraie double livraison (voir en bas).

## Contexte
P3 doit prouver que l'hôte C# se connecte à Teams en Socket Mode (connexion WebSocket sortante, sans endpoint public), qu'une livraison reçue peut recevoir une réponse dans son fil, et qu'une authentification refusée est journalisée **sans contenu**. Aucun message n'est lu ni analysé à cette étape.

## Décisions

1. **Une sonde de connectivité, pas un début de produit.** `ConnectivityProbe` répond par un texte fixe à une @mention et ne lit, n'analyse et ne mémorise rien du message. Elle est **désactivée par défaut** (`PlanSync:ConnectivityProbeEnabled`) et n'est activée que par le profil de lancement `PlanSync-Probe`. Un test garantit qu'aucun autre profil ne l'active, et qu'aucun profil n'active écriture, mode passif ou modèle réel.
2. **Une politique pure, testée sans SDK.** `ConnectivityProbePolicy.Decide` reçoit cinq faits (identifiant d'activité, tenant, canal ou non, expéditeur humain, mention de cette application) et rend une action. Ordre : identifiant → tenant → canal → utilisateur → mention → doublon. Le doublon est vérifié **en dernier** et n'enregistre que les livraisons auxquelles on répond. `Describe` est la seule fonction qui touche l'`Activity` du SDK ; elle est testée sur du JSON d'Activity synthétique.
3. **Réponse dans le fil.** `context.ReplyAsync(texte, new ReplyOptions { Mode = ReplyMode.Thread })` : la réponse reste sous le message qui a déclenché la sonde (ADR 0003). La réponse ne cite pas le message.
4. **Rejeu neutralisé.** `ActivityDeduplicator` : en mémoire, thread-safe, fenêtre de 10 minutes, 2 048 entrées au plus, horloge injectable. Teams peut livrer deux fois ; une seconde livraison ne produit pas de seconde réponse.
5. **Identifiants vérifiés avant de se connecter.** `SocketCredentialsCheck` cite les **noms** des clés manquantes (`AzureAd:TenantId`, `AzureAd:ClientId`, `AzureAd:ClientCredentials:0:ClientSecret`), jamais une valeur.
6. **Échec de démarrage propre.** `SocketHost` attrape l'échec de `StartAsync`, journalise **une ligne** (`[socket] Startup failed (<type>): <première ligne du message>`) et sort avec le **code 2**, au lieu d'une exception non gérée.
7. **Journaux réduits.** `Microsoft.Teams` passe à `Warning` (le niveau `Information` du SDK n'a pas été audité pour le contenu) et `Microsoft.Identity.Web` à `None` : avec un mauvais secret, MSAL écrivait environ 1 170 lignes, désormais environ 600, dont l'essentiel vient des avertissements de réessai du SDK Teams.
8. **Une nouvelle inscription faite par la CLI Teams.** Le guide le prévoit (`teams app create --name "PlanSync Ignite" --messaging-mode socket`). L'inscription Entra préexistante fournie au départ n'était **pas connue** du portail développeur Teams (voir « Preuves »).
9. **Le secret ne passe jamais par la conversation ni par un fichier.** La sortie JSON de `teams app create` contient le secret client ; elle a été analysée **en mémoire** et le secret est parti directement dans `dotnet user-secrets` (affichage : noms de champs et longueurs seulement).

## Preuves obtenues sur le tenant de test

| Constat | Résultat |
|---|---|
| Première inscription (Entra seule), vrai secret | Jeton Entra obtenu, puis **HTTP 401** du service Teams à la négociation Socket Mode (`SocketModeNegotiateException`). Pas de fuite de secret ou de jeton dans la sortie. |
| Même inscription | `teams app get` et `teams app bot get` : **404**. `teams app list` : 6 applications, **aucune** n'a cet identifiant. Elle n'est pas un bot Teams : cause du 401. |
| Faux secret | Entra répond `AADSTS7000215`, l'hôte journalise `Startup failed (MsalServiceException)` et sort avec le **code 2**. Ni le faux secret, ni un jeton, ni l'identifiant du tenant dans la sortie. |
| Nouvelle inscription « PlanSync Ignite » (`botLocation = teams-managed`, `socketMode = True`) | Hôte connecté : régions **emea, amer, apac** `Ready`, statut agrégé `Ready`. Aucune erreur. |
| Application installée dans l'équipe de test (manifeste généré par la CLI, aucune RSC), @mention dans un message racine | Réponse **dans le fil**, texte fixe. Journal : `Activity <id>: Reply.` puis `Replied in the thread. tenant=… team=… channel=…` (identifiants seulement, ni texte ni auteur). |
| Arrêt du processus, relance, @mention dans une **réponse** du même fil | Une seule instance active ; reconnexion des trois régions ; réponse dans le **même** fil. |
| @mention envoyée **avant** le démarrage de l'hôte | Jamais livrée après la connexion : rien n'est rejoué pour un hôte hors ligne (une seule observation). Conséquence produit : un message envoyé pendant une coupure est perdu pour PlanSync ; les phases suivantes relisent le fil (Graph) au prochain déclencheur, elles ne comptent pas sur la livraison. |

## Ce qui n'est PAS prouvé
- **Reconnexion automatique** après une coupure du socket sans arrêt du processus (coupure réseau) : seul l'arrêt/relance du processus a été testé.
- **Déduplication** sur une vraie double livraison : Teams n'en a produit aucune pendant le test ; elle n'est prouvée que par les tests unitaires.
- Les chemins de refus (mauvais tenant, conversation personnelle, expéditeur non humain) ne sont prouvés que sur du JSON synthétique. Sans RSC, Teams ne livre de toute façon que les messages qui mentionnent l'application.
- **Contenu des journaux du SDK en `Information`** : non audité, donc maintenu en `Warning`.
- L'application installée utilise le manifeste **généré par la CLI** (portées `personal`, `team`, `groupChat`, aucune RSC), plus large que le manifeste de référence (`appPackage/`, portée `team` seule) : à remplacer en P4.
- Avertissement du SDK : aucun identifiant de **téléchargement SharePoint** pour un secret client (seules les URL pré-autorisées sont suivies). À réévaluer en P6/P8 (ADR 0005).

## À faire par l'utilisateur
L'ancienne inscription Entra reste intacte dans le tenant et n'est plus utilisée par l'hôte ; elle peut être supprimée si elle n'a pas d'autre usage.
