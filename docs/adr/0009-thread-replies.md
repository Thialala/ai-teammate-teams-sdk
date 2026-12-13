# ADR 0009 — Réponses différées dans le bon fil (P5)

**Statut :** accepté. **Critère de P5 atteint sur le tenant de test, avec une réserve** : la réponse différée en L2 sous la bonne racine, vérifiée par Graph, et la séparation de deux fils sont prouvées. La sérialisation de mentions rapprochées dans un même fil n'est prouvée que hors ligne (voir en bas).

## Contexte
Critère de P5 (guide, tableau des phases) : *toute réponse en L2 sous la bonne racine ; aucun mélange ; refus sûr si racine absente*. Le prompt ajoute :
- item 6 : le contexte de confiance vient de l'Activity ; `conversation.id` reste opaque ; un déclencheur en L1 (message racine) comme en L2 (réponse) reçoit une réponse **en L2 sous la racine** ; jamais de repli vers un nouveau message si le contexte ne peut pas être vérifié ;
- item 7 : en différé, utiliser la réponse en fil **au niveau de l'application** (`teams.ReplyAsync`) avec l'identifiant de canal, l'identifiant de racine et l'adresse de service régionale **mémorisés et vérifiés** ; jamais d'envoi au niveau du canal ;
- ADR 0003 : accuser réception vite, travailler en arrière-plan, un traitement à la fois par fil.

En P3 et P4, toutes les réponses partaient **pendant** le tour (`ctx.ReplyAsync`) : le SDK connaissait encore l'Activity. P5 prouve le chemin qui servira au produit : le handler rend la main tout de suite, et la réponse part **plus tard**, depuis une tâche de fond qui n'a plus que l'adresse mémorisée.

## Décisions

1. **Un seul point d'envoi différé : `SdkThreadReplyTransport`** (module Teams).
   - Il appelle `TeamsBotApplication.ReplyAsync(channelId, rootMessageId, text, serviceUrl, null, ct)` : une réponse dans la chaîne de la racine. Cette méthode n'a **pas de repli** ; une erreur remonte et rien n'est publié ailleurs. *Depuis P7*, la même méthode reçoit un `MessageActivityInput` en Markdown étendu au lieu d'un texte brut (lignes séparées, ponctuation échappée : ADR 0011, décision 11). La route est inchangée, et la preuve P7 l'a revérifiée dans un vrai fil.
   - **L'adresse de service est toujours passée.** Si on passe `null`, le SDK prend la **dernière** adresse qu'il a vue, peut-être celle d'un autre fil. Le transport passe toujours celle mémorisée avec le fil.
   - `SendAsync` (niveau application ou niveau tour) n'est **jamais** appelé : sans chaîne de réponse, il crée un message au niveau du canal. `ArchitectureTests` le vérifie dans tous les dossiers qui ont accès au SDK Teams.
   - Les cartes ne passent pas encore par ce transport (`NotSupportedException`) : elles arrivent avec les phases des cartes.

2. **L'adresse est vérifiée avant chaque envoi** (`ThreadReplyAddressCheck`). Elle est refusée, jamais « réparée », si :

   | Problème | Pourquoi c'est dangereux |
   |---|---|
   | `WrongApp` | l'adresse a été construite pour une autre application |
   | `MissingTenant`, `MissingTeam`, `MissingChannel` | on ne sait pas où l'on publierait |
   | `MissingRoot` | **sans racine, la réponse deviendrait un nouveau message** au niveau du canal |
   | `ConversationIdInsteadOfChannel` (un `;` dans le canal ou la racine) | c'est un `conversation.id` complet (`19:…;messageid=…`), qui doit rester opaque ; il n'est jamais découpé |
   | `InsecureServiceUrl` | l'adresse de service doit être absolue et en `https` |

   Un refus lève `ThreadAddressException` : **rien** n'est envoyé.

3. **Une clé d'idempotence = une seule publication, et jamais pour un autre fil.**
   - 32 appels simultanés avec la même clé → **un** envoi.
   - La même clé pour un autre fil → refus (`InvalidOperationException`). C'est un bug en amont, et le refuser empêche deux fils de se mélanger.
   - Un envoi en échec est **oublié** : l'appelant peut décider de réessayer. Le transport ne réessaie **jamais** tout seul, car après un délai dépassé le message existe peut-être déjà, et un second envoi le dupliquerait.
   - Teams doit renvoyer l'identifiant du message créé. Sans lui, on ne peut pas vérifier sa place : c'est une erreur.
   - Mémoire bornée (4 096 clés, en mémoire, une instance : ADR 0003).

4. **Un traitement à la fois par fil : `ThreadWorkQueue`** (Flow).
   - `Enqueue` rend la main immédiatement : le handler accuse réception de l'Activity bien avant les 25 s du Socket Mode.
   - Chaque fil a sa « file » : ses travaux passent un par un, dans l'ordre d'arrivée. Deux fils avancent **en parallèle** sans s'attendre.
   - Au plus `MaxQueuedRunsPerThread` (8) travaux en attente par fil ; au-delà, le travail est abandonné et compté (`mention.Dropped`).
   - Un travail en échec est signalé pour **son** fil et ne bloque pas le suivant.
   - À l'arrêt : les nouveaux travaux sont refusés, ceux en attente abandonnés, ceux en cours annulés.
   - Chaque travail capture **sa propre** adresse au moment où il est créé. Il ne lit jamais un « contexte courant ».
   - **Reporté à P9** : la coalescence (fusionner plusieurs messages rapprochés d'un fil en une seule analyse). Elle n'a de sens qu'avec le mode passif ; ADR 0003 est annoté.

5. **`InboundMessageReader` (P4) joue le rôle de « résolveur d'adresse ».** Le module Teams prévoyait une classe `ThreadAddressResolver` ; elle aurait refait le même travail. L'adresse (`ThreadAddress`) est lue une fois depuis l'Activity authentifiée, puis transportée telle quelle jusqu'à l'envoi.
   - La correspondance entre identifiants Teams et Graph (`team.aadGroupId`, `channel.id`, `replyChain.id`) est prouvée en réel depuis P4.

6. **Une vérification, pas encore le produit : `ThreadReplyCheck`** (Flow), activée par le profil `PlanSync-ThreadCheck`.

   | Étape | Où | Si le message échoue |
   |---|---|---|
   | 1. Liste autorisée (`ScopePolicy`) | dans le tour | compté `outOfScope.<raison>`, rien n'est mis en file |
   | 2. @mention de cette application | dans le tour | compté `passive` |
   | 3. Mise en file pour **ce** fil | dans le tour | `mention.Dropped` si la file du fil est pleine |
   | 4. Attente (`ThreadReplyCheckDelay`, 5 s) | en arrière-plan | — |
   | 5. Réponse par le transport différé | en arrière-plan | `Refused` (adresse) ou `Failed` (type d'erreur) |
   | 6. **Vérification de la place** : relecture du fil par Graph (jusqu'à 3 fois) ; le message publié doit être une **réponse** de la bonne racine | en arrière-plan | `NotFoundUnderTheRoot` ou `NotVerifiable` |

   - Texte publié : *« PlanSync thread check `<tag>`: reply `<n>` in this thread. It answers a mention in a reply / the root message and was sent 5 s later, from background work. Nothing was analysed or stored. »*
   - `<tag>` : 6 caractères hexadécimaux tirés d'un SHA-256 de la clé du fil. Il distingue les fils dans Teams et dans les journaux sans montrer leurs identifiants.
   - `<n>` : numéro de réponse **propre à chaque fil**. Deux fils entrelacés doivent garder chacun leur numérotation.
   - Désactivée par défaut ; un seul profil l'active ; l'hôte refuse de démarrer si deux vérifications sont activées ensemble (code 3).
   - Journaux : codes, compteurs, tag du fil et identifiant d'activité. Jamais de texte ni d'auteur.

## Ce que P5 ne couvre pas encore (prompt, items 6 à 8)
- **Cartes, progression, clic de bouton et mise à jour de la carte partagée** : leur place dans le fil sera prouvée avec les phases qui les créent (P7, P8). Le transport refuse aujourd'hui les cartes plutôt que de les envoyer sans preuve.
- **Test UX Ignite (item 8)** : résumé d'un fil synthétique, carte d'actions collaborative, action d'un autre utilisateur, mise à jour de la carte et accusé de réception **ciblé**. Le résumé exige un **appel réel au modèle**, donc votre accord explicite. Il est séparé de P5 (« P5b »), **reporté à P6**, et reste derrière `UxSmokeTestEnabled` (faux par défaut).
- **Deux utilisateurs distincts** : la vérification de P5 ne dépend pas de l'auteur ; ce point compte pour l'approbation (P8).

## Question ouverte, tranchée par la preuve réelle
L'identifiant renvoyé par Teams après `ReplyAsync` (`SendActivityResponse.Id`) est-il le même que l'identifiant du message dans Graph ? La documentation ne le dit pas. La vérification de place devait le révéler :
- `UnderTheRoot` → oui, et la place est prouvée par Graph ;
- `NotFoundUnderTheRoot` alors que la réponse est visible au bon endroit → les identifiants diffèrent, et la vérification devra comparer autrement.

**Réponse : oui.** Les trois réponses publiées sur le tenant ont été retrouvées par Graph parmi les réponses de leur racine (`placement=UnderTheRoot`), dès la première lecture. L'identifiant renvoyé par le SDK sert donc directement à vérifier la place d'une réponse.

## Preuves obtenues sur le tenant de test

Profil `PlanSync-ThreadCheck`, 13/12/2026, une seule instance, canal pilote. Les tags et les numéros viennent des journaux, qui ne contiennent ni texte ni auteur.

| Étape (guide P5, §6) | Journal | Résultat |
|---|---|---|
| 5. @mention dans un **autre canal** de l'équipe | `OutOfScope (WrongChannel)` | ✅ aucune réponse, rien en file |
| 1. Nouveau message racine (fil A) avec @mention | fil `a25317` : `reply 1 (mention in the root) Replied, placement=UnderTheRoot` | ✅ déclencheur en **L1**, réponse en **L2** sous la racine, envoyée en arrière-plan |
| 2. Réponse dans le fil A avec @mention | fil `a25317` : `reply 2 (mention in a reply) Replied, placement=UnderTheRoot` | ✅ déclencheur en **L2**, réponse sous la **même** racine ; numérotation suivie dans le fil |
| 4a. Nouveau fil B avec @mention | fil `c8c382` : `reply 1 (mention in the root) Replied, placement=UnderTheRoot` | ✅ autre tag, numérotation **propre** au fil B : aucun mélange avec A |
| 3. Deux @mentions rapides dans le fil A | **aucune Activity reçue** | ❌ non prouvé |
| 4b. @mention dans A juste après une mention dans B | **aucune Activity reçue** | ❌ non prouvé |

Autres constats :
- Aucun refus d'adresse, aucun échec d'envoi, aucune erreur de file.
- Juste après la réponse du fil B, les trois régions du Socket Mode (`amer`, `emea`, `apac`) se sont **reconnectées** d'elles-mêmes. À partir de ce moment, l'hôte n'a plus reçu **aucune** Activity : ni mention, ni message passif, ni doublon. Pourtant, les étapes 3 et 4b ont été envoyées deux fois dans Teams. Une seule instance tournait (vérifié dans la liste des processus).

## Ce qui n'est PAS prouvé (à ce stade)
- **La sérialisation en réel** (étapes 3 et 4b) : deux mentions rapprochées dans un fil, et deux fils entrelacés. Elle est prouvée **hors ligne** (`ThreadTransportTests` : ordre, un travail à la fois, 8 fils × 25 travaux sans chevauchement), pas sur le tenant.
- **La livraison après une reconnexion du Socket Mode.** Deux explications sont possibles, et rien ne permet encore de trancher :
  - les messages ont été envoyés pendant une coupure, et le Socket Mode ne relivre jamais (constaté en P3) ;
  - les sockets se disent prêtes (`Aggregate status: Ready`) mais ne reçoivent plus rien.

  Le second cas serait grave : PlanSync deviendrait muet sans le savoir. **À vérifier au début de la preuve réelle de P6** : redémarrer l'hôte, envoyer une mention, attendre une reconnexion, puis envoyer une autre mention. Ce point concerne aussi l'exploitation (P10) : le mode HTTPS, prévu pour la production, n'a pas ce problème de socket.

  **Vérifié en P6 (13/12/2026, ADR 0010)** : après une reconnexion spontanée des trois régions, la mention suivante a été reçue et traitée. Le second cas n'a donc pas été reproduit. Une seule observation ne prouve pas qu'il n'arrive jamais : un compteur d'Activities reçues par période (P10) le rendrait visible en exploitation.
- Cartes, progression, clic et carte partagée dans le fil : P7, P8.
- Test UX Ignite (« P5b ») : reporté à P6, qui branchera de toute façon le modèle réel (décision du 13/12/2026).
