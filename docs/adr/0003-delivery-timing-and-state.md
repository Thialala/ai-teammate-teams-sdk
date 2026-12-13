# ADR 0003 — Livraison des activités, délais et état

**Statut :** accepté (P1). À confirmer par les tests tenant de P3, P5 et P8.

## Contexte
Teams livre les activités soit par **Socket Mode** (WebSockets sortants ouverts par notre processus, pour le développement local), soit par un **endpoint HTTPS** (recommandé en production). Les handlers sont identiques ; seul le branchement de l'hôte change (`SocketHost` / `HttpsHost`). Le Socket Mode impose des règles qui n'apparaissent pas dans le diagramme du guide.

## Faits documentés (Teams, `agent-connectivity`)
- Teams attend la réponse **25 secondes** au plus (`deadlineMs`) pour une activité reçue sur la socket.
- Pas de nouvelle tentative sur la socket pour une réponse en retard ; une activité peut néanmoins arriver **deux fois** (dédoublonner sur `activity.id`).
- L'**ordre** de livraison n'est pas garanti.
- Le SDK ouvre une socket par région (`amer`, `emea`, `apac` par défaut) ; 4 connexions au maximum par région.
- Un refus 403 « non activé pour ce bot » est terminal pour le SDK : il faut redémarrer l'hôte.

## Décisions
1. **Accuser réception vite, travailler en arrière-plan.** Un handler ne fait jamais Graph + modèle + Word dans le délai de réponse. Il valide l'identité et le périmètre, mémorise le déclencheur, répond, puis traite dans une tâche suivie (annulable à l'arrêt). Cela vaut aussi pour `Approve` : réponse d'invoke immédiate (état « en cours »), écriture et mise à jour de la carte ensuite.
2. **Un traitement à la fois par fil** (sérialisation), avec une courte coalescence configurable des messages rapprochés. Les messages de fils différents sont traités indépendamment.
   *Note P5 (ADR 0009) : la sérialisation par fil existe (`Flow/ThreadWorkQueue`). La coalescence est reportée à P9 : elle ne sert qu'au mode passif, où plusieurs messages rapprochés doivent donner une seule analyse.*
3. **Dédoublonnage par `activity.id`** avant tout traitement, et par ensemble de changements canonique + version du plan à l'intérieur d'un fil.
4. **Pas de nouveau message racine.** Si le contexte du fil (racine, canal, équipe, tenant) ne peut pas être vérifié, on ne publie rien. Aucun repli vers un envoi de niveau supérieur.
5. **État en mémoire, jetable, une seule instance.** Une proposition inconnue, expirée, remplacée ou perdue ne peut jamais écrire. On ne promet pas « exactement une fois » entre plusieurs instances ni après redémarrage sans preuve : si une coordination sûre est impossible, on reste au stade proposition et on décrit la modification minimale à prévoir.
6. **Le profil HTTPS** est préparé (mêmes handlers, `ReplyMode.Thread`) mais n'écoute que sur loopback tant qu'un endpoint public n'est pas explicitement approuvé (`LoopbackOnlyGuard`). Aucun hébergement n'est provisionné.

## Conséquences
- Les tests de P2 simulent le retard et le doublon sans réseau.
- Un succès en Socket Mode ne prouve rien pour HTTPS ; la production exige sa propre recette.
