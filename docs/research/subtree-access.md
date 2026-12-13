# Scoping editing rights to part of the tree in other CMSs

Research for deciding how a grant's **subtree limit** should behave in Aronia ([09](../spec/09-security.md), the grant
limits "site, subtree, types, locales, own entries" that are planned but not built). The question is editing, not
reading published content (that is [read-access.md](read-access.md)): "authors may only work under `/blog/`", with
inheritance, and what that means for moves, creation, drafted places, the editor's view of the tree, references,
publishing and changesets.

Read from each CMS's own docs, API references and source in December 2026. Every claim carries its source. Source links
are pinned to the commit read where the repository was cloned (Umbraco `a508038`, Workbench Access `b77a6a4`); others point
at the default branch. "Unconfirmed:" marks what no primary source settled.

## Synthesis

### The common model

- **Tree CMSs scope by an ancestor, and a node's rights are recomputed from its current ancestors on every check.**
  Umbraco (start nodes plus granular permissions), Optimizely (an ACL per item, inherited from the closest parent),
  Sitecore (inherited access rights), AEM/JCR (ACEs inherited down the path) and Magnolia (path patterns). None of them
  copies rights onto descendants: Umbraco walks the node's path at check time
  ([`CalculatePermissionsForPathForUser`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/UserService.cs#L2515-L2588)),
  Oak evaluates entries "inherited throughout the item hierarchy"
  ([Oak](https://jackrabbit.apache.org/oak/docs/security/permission/evaluation.html)).
- **Two layers are usual:** a *boundary* (which part of the tree a person can reach at all: Umbraco's start nodes,
  Storyblok's `allowed_paths`, Workbench Access's sections) and *verbs* inside it (create, update, publish, move,
  delete, often per node with inheritance). Umbraco checks both on every content check: path access first, then the
  permission set ([`AuthorizeAccessAsync`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/ContentPermissionService.cs#L47-L80)).
- **Headless CMSs without a tree scope by a filter over the item's own fields.** Sanity (GROQ filter, no dereferencing),
  Contentful (tags, content type), Payload (an access function returning a `Where`), Directus (filter rules). A
  "subtree" there is a denormalised field (a section, a tag, a breadcrumb), which the editor can usually change, so the
  question "may this edit take the item out of my scope?" comes back as a field rule.
- **Combining grants:** most are additive (Umbraco across groups, Optimizely "selected access rights prevail over cleared
  access rights", Sanity, Directus, Contentful's allow rules). Explicit deny exists in Sitecore ("Denied overrides
  Allowed"), Storyblok ("the deny status prevails"), Contentful (deny policies "reduce that set" across all roles),
  JCR/AEM and Magnolia, where the *most specific* entry usually wins and Adobe advises "Use Deny sparingly".

### Moves: where the check happens

| CMS | Source | Destination | Descendants | Rights after the move |
|---|---|---|---|---|
| Umbraco | Move on the page | Create on the new parent | Not checked | Inherited ones follow the new path; explicit ones stay with the node |
| Optimizely | `requiredSourceAccess` (default unconfirmed) | Create, plus Publish if the page is published | Unconfirmed | Inherited ACL follows the new parent (unconfirmed for pages; documented for approval sequences on assets) |
| Sitecore | Read + Delete on the item (legacy API, unconfirmed) | Create on the destination | Unconfirmed | Inherited rights from the new ancestors |
| JCR / AEM | As a remove (`rep:removeNode`, `jcr:removeChildNodes` on the parent) | As an add (`jcr:addChildNodes` on the new parent) | "items in the subtree are not checked" | Inherited ACEs from the new ancestors; the node's own `rep:policy` moves with it |
| Craft | `saveEntries` on the section (any entry) | Same structure only | Not checked | No per-node rights |
| Storyblok | `move_story` permission | Unconfirmed | Unconfirmed | `allowed_paths` are ids, so a folder's grant covers what is under it now |
| Drupal + Workbench Access | `update` on the node (its current section) | The section widget only offers the editor's sections (form only) | n/a | Section is a field; rights follow it |

- **Source and destination, both, is the rule** wherever a move is a first-class operation (Umbraco, Optimizely,
  Sitecore, JCR): a move is checked as "remove here" plus "create there". Nobody checks the moved node's descendants;
  JCR says so outright.
- **Rights after a move are never copied.** Inherited rights are recomputed from the new ancestors, explicit ones travel
  with the node. A page that leaves a restricted branch loses that branch's restrictions, and one that enters a branch
  becomes editable by that branch's editors, at once.
- **Where the move isn't a first-class operation** (Drupal's section field, Payload's `parent`, Directus's relation,
  Sanity's and Contentful's fields), the destination check is easy to miss. Payload applies an update's `Where` to the
  stored document only, so a person can save a document out of their own scope unless the function also checks `data`
  ([source](https://github.com/payloadcms/payload/blob/main/packages/payload/src/collections/operations/updateByID.ts));
  Workbench Access enforces the destination only by removing options from the form widget, with no validation
  constraint in the module ([source](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/src/Plugin/AccessControlHierarchy/Taxonomy.php#L190-L210)).
  Directus is the exception that does it right: item rules filter the stored item, and separate *validation* rules are
  run against the incoming payload ([source](https://github.com/directus/directus/blob/main/api/src/permissions/modules/process-payload/process-payload.ts)).

### Published tree or draft tree?

- **Every tree CMS here has one tree, and a page's place in it is not versioned.** Umbraco, Optimizely, Sitecore and AEM
  all move the node itself; the check runs against the node's current path, whether or not the page is published.
  Unpublished pages sit in that same tree and are scoped by it. Unconfirmed: none of them documents a move as a drafted
  change that waits for publishing; AEM's wizard instead unpublishes the page and republishes it at once
  ([AEM](https://experienceleague.adobe.com/en/docs/experience-manager-cloud-service/content/sites/authoring/sites-console/managing-pages)).
- **Staged, multi-item publishing (Optimizely projects, Drupal Workspaces, Storyblok releases, Contentful releases) is
  checked per item for editing, but not always for publishing.** Optimizely's project list shows only items "you have
  publish rights to" and lets code skip the check with `AccessLevel.NoAccess`
  ([Optimizely](https://docs.optimizely.com/cms-13/docs/program-projects)); Drupal publishes a workspace on the
  workspace's own `edit` permission, with no per-entity check
  ([source](https://git.drupalcode.org/project/drupal/-/blob/11.x/core/modules/workspaces/src/Provider/WorkspaceProviderBase.php)).
- **Consequence for Aronia:** with drafted places and changesets that move pages, "where is this page" has up to three
  answers (published placement, drafted place in the shared draft, the place a changeset gives it). Nobody here has
  that problem, so there is no precedent to copy; the closest rule is JCR's: check the operation against both ends
  as they stand when it runs.

### Seeing the rest of the tree

- **Ancestors are shown, but marked.** Umbraco shows the ancestors of a start node "marked as 'no access'" so people can
  browse to it
  ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Services/Entities/UserStartNodeEntitiesService.cs#L40));
  Storyblok hides content and folders outside the allowlist only when "Hide content/folders if unauthorized" is set
  ([Storyblok](https://www.storyblok.com/docs/concepts/roles)); Sitecore and Optimizely hide what can't be read.
- **Editing scope and reading scope are often separate.** Workbench Access restricts editing only: "does not provide any
  content filtering ... for users trying to view that content" ([drupal.org](https://www.drupal.org/project/workbench_access)).
  Umbraco ties both to the start node, including the editor's search
  ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/IndexedEntitySearchService.cs#L79-L81)).

### Content outside the tree and references

- Shared, non-tree content (authors, tags, media) is scoped by **a separate boundary** (Umbraco's media start nodes,
  Storyblok's `asset_folder_ids`, Contentful's content-type and tag rules) or not at all.
- **Pickers are the leak.** Umbraco gives each picker data type an "ignore user start nodes" switch
  ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/PropertyEditors/IIgnoreUserStartNodesConfig.cs)),
  because links across sections are normal. Sanity warns that a read-scoped editor can't see referenced products in
  the picker ([Sanity](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). AEM's move
  wizard edits and republishes *other* pages that link to the moved one, so a regional editor's move fails on pages
  outside their region ([community thread, not official](https://experienceleaguecommunities.adobe.com/t5/adobe-experience-manager/issue-with-move-operation-permissions/m-p/743626)).

### Where they get it wrong (the bug record)

Umbraco's advisories are a catalogue of what a subtree limit has to cover, every one of them an endpoint that checked
the section but not the node's path:

- search endpoints returning content outside a branch ([GHSA-w5q3-9wf8-43gg](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-w5q3-9wf8-43gg));
- version history ([GHSA-w5jr-cmfx-544x](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-w5jr-cmfx-544x));
- URL, imaging and *reference* lookups ([GHSA-xqwv-jvcm-5vjq](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-xqwv-jvcm-5vjq));
- retrieving or deleting items in folders by manipulating URLs ([CVE-2025-27602](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-wx5h-wqfq-v698));
- granting a user group start nodes outside the granter's own ([GHSA-r4qv-c8pg-qq59](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-r4qv-c8pg-qq59), self-escalation);
- publishing with only send-for-approval rights ([CVE-2023-48227](https://github.com/umbraco/Umbraco-CMS/security/advisories/GHSA-335x-5wcm-8jv2)).

### Best practice and mistakes, for Aronia

1. **One check, in the core, over the node's current ancestors**, used by every read and write path (tree, search,
   find, history, references, diff, preview). Umbraco's record shows that each new endpoint is a new hole when the
   check is per endpoint.
2. **Moves need the right at both ends.** Check the page at its current place (as the operation sees it) and the new
   parent. Descendants go along unchecked everywhere; decide explicitly whether a subtree with pages the mover can't
   edit may be moved (nobody refuses it).
3. **Validate the result, not just the target** (Directus's validation rules, Payload's missing check): an edit that
   changes where a page lives is a move and must pass the destination check.
4. **Inherit by recomputation, never by copying.** Rights change with the new parent at once; that is what everyone does
   and what people expect.
5. **Granting is bounded by the granter's own scope** (GHSA-r4qv-c8pg-qq59).
6. **Show ancestors as context, read-only**, so people can navigate to their branch.
7. **Shared content needs its own scope** (types, library folders), and pickers should be allowed to reach outside the
   subtree for reading, since links across sections are normal.
8. **Publishing a set must check every item for the publisher** (Optimizely lists only what you can publish; Drupal
   doesn't check). With approvals, the approver's scope should cover every entry in the changeset.
9. **Additive grants, no deny.** Deny rules (Sitecore, Storyblok, Contentful, AEM) make the answer depend on order and
   group membership; Adobe advises against them.
10. **Don't cache scopes across moves.** Umbraco caches start nodes per user for 2 minutes
    ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Models/UserExtensions.cs#L267-L292));
    ids are stable, but paths aren't, so it caches ids and reads paths fresh. Sanity says Studio sessions cache
    permissions until reload ([Sanity](https://www.sanity.io/docs/content-lake/roles-concepts)).

---

## Umbraco (17–18)

1. **Expressed as** start nodes (content, media, elements, blueprints) on a user group or a user, plus default
   permissions per group and *granular permissions* per document
   ([docs](https://docs.umbraco.com/umbraco-cms/manage-and-publish-content/users-and-members/users)). Group start nodes
   are unioned (the topmost wins when one is under another); a user's own start nodes replace any group start node above
   or below them ([`CombineStartNodes`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Models/UserExtensions.cs#L503-L568)).
   No start node means no access ([`HasPathAccess`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Security/ContentPermissions.cs#L85-L101)).
2. **Inheritance:** for each group, the deepest node on the path with explicit permissions wins; with none, the group's
   defaults apply; the result is the union over the user's groups
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/UserService.cs#L2515-L2588)).
   An explicit set *replaces* the defaults for that node and below; no deny. Path access (start node) is checked before
   permissions ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/ContentPermissionService.cs#L67-L79)).
3. **Moves:** Move (`ActionMove`) on the page and Create (`ActionNew`) on the target; nothing on the old parent or the
   descendants ([`MoveDocumentController`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Controllers/Document/MoveDocumentController.cs#L63-L75)).
   Copy is Copy on the source plus Create on the target ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Controllers/Document/CopyDocumentController.cs#L63-L70)).
   After a move, inherited permissions come from the new path (computed per check); explicit ones are stored per node
   and go with it (same source as 2). Sorting needs Sort on the parent and every sorted child
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Controllers/Document/SortDocumentController.cs#L62-L65)).
4. **Creating:** Create on the parent ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Controllers/Document/CreateDocumentControllerBase.cs#L28-L31)).
   Unpublished pages live in the same tree under their parent. Unconfirmed: the parent is not versioned (a move of a
   published page takes effect without publishing).
5. **Editor view:** ancestors of start nodes appear "marked as 'no access'"
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Services/Entities/UserStartNodeEntitiesService.cs#L40)); search is limited to
   start nodes unless `ignoreUserStartNodes` ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/IndexedEntitySearchService.cs#L79-L81)).
6. **References:** content, media, multi-node tree, URL and rich-text pickers can be configured to ignore start nodes
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/PropertyEditors/IIgnoreUserStartNodesConfig.cs)). Media has its own start nodes.
7. **Publishing:** Publish is a per-node permission; "publish with descendants" checks the whole branch
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Cms.Api.Management/Controllers/Document/PublishDocumentWithDescendantsController.cs#L63-L66),
   [`AuthorizeDescendantsAccessAsync`](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Services/ContentPermissionService.cs#L83-L128)).
   Approvals are the paid Umbraco Workflow package, whose flows use "the permissions set on the node (or content type,
   or inherited from an ancestor node)" ([docs](https://docs.umbraco.com/umbraco-workflow/getting-started/configuration)).
   No multi-item changesets in core.
8. **Pitfalls:** the advisories listed in the synthesis; start nodes cached per user for 2 minutes
   ([source](https://github.com/umbraco/Umbraco-CMS/blob/a5080381e2bacf92b910ea15a3871da21a7cbe51/src/Umbraco.Core/Models/UserExtensions.cs#L267-L292)).

## Optimizely CMS 12

1. **Expressed as** an ACL per content item: Read, Create, Change, Delete, Publish, Administer for users and groups
   ([docs](https://docs.optimizely.com/cms-12/docs/access-rights-without-opti-id)). Create is "under the item".
2. **Inheritance:** "Content inherits access rights from its closest parent item by default"; clearing "Inherit settings
   from parent item" breaks it; "Apply settings for all subitems" pushes the parent's rights down, also onto items that
   broke inheritance, adding but not removing. No deny: "selected access rights prevail over cleared access rights", and
   group rights add up ([webhelp](https://webhelp.optimizely.com/latest/EN/content-cloud-for-administrators/access-rights.htm)).
3. **Moves:** `Move(content, destination, requiredSourceAccess, requiredDestinationAccess)`
   ([API](https://world.optimizely.com/CsClassLibraries/cms/EPiServer.IContentRepository?version=12)). The default overload: "The user will
   always need at least Create access at the destination", and Publish too if the page is published
   ([API](https://world.optimizely.com/CsClassLibraries/cms/EPiServer.IContentRepositoryExtension?version=12)).
   Unconfirmed: the default source access level. Unconfirmed: inheriting items take the new parent's ACL (follows from
   "inherits from its closest parent"). Documented for approval sequences: an asset moved to another folder "takes the
   new folder's sequence", and one in review keeps the old one until decided
   ([docs](https://docs.optimizely.com/cms-13/docs/approve-sequences)).
4. **Creating:** Create on the parent. Unpublished items are in the one tree.
5. **Editor view:** without Read "the content is invisible" ([docs](https://docs.optimizely.com/cms-12/docs/access-rights-without-opti-id)).
6. **References:** Unconfirmed.
7. **Publishing:** Publish per item. Approval sequences are set per node and inherited ("If the parent approval sequence
   changes, the current item changes with it"), with "Prevent users from approving their own changes"
   ([docs](https://docs.optimizely.com/cms-13/docs/approve-sequences)). Projects (multi-item): the project's
   Ready-to-Publish list shows items "you have publish rights to"; code can pass `AccessLevel.NoAccess` to skip the check
   and publish a subset ([docs](https://docs.optimizely.com/cms-13/docs/program-projects)).
8. **Pitfalls:** "Apply settings for all subitems" overrides items that broke inheritance (see 2).

## Sitecore (XP 10.x)

1. **Expressed as** access rights per item and account: Read, Write, Rename, Create, Delete, Administer, Inheritance,
   field, language and workflow rights ([docs](https://doc.sitecore.com/xp/en/developers/105/platform-administration-and-architecture/the-access-rights.md)).
2. **Inheritance:** on by default; denying the Inheritance right breaks it for an account. "Denied overrides Allowed";
   rights on a user account override a role's; rights set on an item override those inherited
   ([docs](https://doc.sitecore.com/xp/en/developers/105/platform-administration-and-architecture/assigning-access-rights.md),
   [docs](https://doc.sitecore.com/xp/en/developers/100/platform-administration-and-architecture/the-inheritance-access-right.html)).
3. **Moves:** Unconfirmed (legacy API reference, archive unreachable): `CanMoveTo` needs Read and Delete on the item and
   Create on the destination. Unconfirmed: inherited rights after a move come from the new ancestors.
4. **Creating:** Create "controls whether a user can create child items" (docs above).
5. **Editor view:** Read "controls whether a user can see an item in the content tree" (docs above).
6. **References:** Unconfirmed.
7. **Publishing:** workflow rights per state and command (Workflow State Write/Delete, Workflow Command Execute; docs
   above). Unconfirmed: per-subtree publish rights.
8. **Pitfalls:** Delete "also deletes all child items", even where Delete is denied on some of them (docs above).

## Drupal (Workbench Access, Group, Content Moderation, Workspaces)

1. **Expressed as** Workbench Access *sections*, from a taxonomy or a menu hierarchy, assigned to users or roles; a
   node's section is a field (or its menu link) ([drupal.org](https://www.drupal.org/project/workbench_access),
   [source](https://git.drupalcode.org/project/workbench_access/-/tree/b77a6a46b23feb91679a08a86161562b3bc8cac4/src/Plugin/AccessControlHierarchy)).
   Group scopes content by membership in a group (a relationship entity), not a tree
   ([docs](https://www.drupal.org/docs/extending-drupal/contributed-modules/contributed-module-documentation/group)).
2. **Inheritance:** a user's section covers its child sections
   ([`checkTree`](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/src/WorkbenchAccessManager.php#L90-L115)).
   It only ever forbids or is neutral; users still need Drupal's own edit permissions. Unassigned nodes are left alone
   unless "Deny access to unassigned content" is set
   ([source](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/src/AccessControlHierarchyBase.php#L191-L215)).
3. **Moves** (changing the section): `update` is checked against the node's current section
   ([source](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/workbench_access.module#L57-L69));
   the form removes sections the editor lacks from the widget and keeps hidden existing values
   ([source](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/src/Plugin/AccessControlHierarchy/Taxonomy.php#L190-L210)).
   Unconfirmed: no validation constraint was found, so a save outside the form (REST, JSON:API) may move a node into a
   section the editor doesn't hold.
4. **Creating:** allowed when the user has any section; the section chosen is limited by the form
   ([source](https://git.drupalcode.org/project/workbench_access/-/blob/b77a6a46b23feb91679a08a86161562b3bc8cac4/workbench_access.module#L95-L127)).
5. **Editor view:** no filtering of viewing ("only controls access to content editing"), but Views can filter by section
   ([drupal.org](https://www.drupal.org/project/workbench_access)).
6. **References:** not scoped by the module (it skips `view`, source in 3).
7. **Publishing:** Content Moderation's workflows apply per bundle and grant "use {workflow} transition {transition}"
   permissions site-wide ([docs](https://www.drupal.org/docs/8/core/modules/content-moderation/overview),
   [source](https://git.drupalcode.org/project/drupal/-/blob/11.x/core/modules/content_moderation/src/Permissions.php)), so a
   section limit comes only from Workbench Access's `update` check. Workspaces (multi-item staging) publish on the
   workspace's `edit` permission alone, and a "Bypass content entity access in own workspace" permission exists
   ([source](https://git.drupalcode.org/project/drupal/-/blob/11.x/core/modules/workspaces/src/Provider/WorkspaceProviderBase.php),
   [permissions](https://git.drupalcode.org/project/drupal/-/blob/11.x/core/modules/workspaces/workspaces.permissions.yml)).
8. **Pitfalls:** the form-only destination check (3); publishing a workspace doesn't recheck its entities (7).

## Storyblok

1. **Expressed as** a custom role's `allowed_paths` and `blocked_paths`, which are *story ids* (folders or stories),
   Elite plan ([API](https://www.storyblok.com/docs/api/management/space-roles/the-space-role-object)).
2. **Inheritance:** Unconfirmed that a folder in `allowed_paths` covers its stories and subfolders (a third-party
   summary says so; the official pages fetched don't). Assets and blocks have explicit "apply to subfolders" options
   ([docs](https://www.storyblok.com/docs/concepts/roles)). "When two roles have conflicting permissions, the deny status
   prevails" (same).
3. **Moves:** a separate `move_story` permission ("Move stories between folders",
   [API](https://www.storyblok.com/docs/api/management/space-roles/the-space-role-object)). Unconfirmed: whether the destination
   must be in `allowed_paths`.
4. **Creating:** Unconfirmed.
5. **Editor view:** `view_content` / `view_folders` hide everything not in `allowed_paths` (API above).
6. **References:** Unconfirmed. Assets have their own `asset_folder_ids`; languages, components and fields have their own
   allow and deny lists (API above).
7. **Publishing:** `publish_stories`, `publish_folders`; workflow stages carry `allow_publish` and who may change stage
   ([API](https://storyblok.com/docs/api/management/workflow-stage/workflow-stage-object.md)); releases can be restricted to roles
   ([docs](https://www.storyblok.com/docs/manuals/roles.md)).
8. **Pitfalls:** Unconfirmed.

## Sanity

1. **Expressed as** custom roles whose content resources are GROQ filters, Enterprise only
   ([docs](https://www.sanity.io/docs/custom-roles)). No tree; a section must be a field in the document.
2. **Inheritance:** none. Filters "can't follow references", so data must be denormalised
   ([docs](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)). Additive across roles; a
   misconfigured filter (a missing attribute) "can silently escalate privileges"
   ([docs](https://www.sanity.io/docs/custom-roles)).
3. **Moves:** changing the field. Unconfirmed: whether the document after the mutation must still match the filter.
4. **Creating:** drafts are `drafts.<id>` and need their own grant (`_id in path("drafts.**")`)
   ([docs](https://www.sanity.io/docs/custom-roles)).
5. **Editor view:** filtered by read grants; Studio caches permissions until reload
   ([docs](https://www.sanity.io/docs/content-lake/roles-concepts)).
6. **References:** a type-scoped editor can't see referenced documents of other types in the picker
   ([docs](https://www.sanity.io/docs/content-lake/build-a-custom-role-with-the-access-api.md)).
7. **Publishing:** modes `read`, `create` (drafts), `publish`; releases have their own action ids
   (`_.releases.*.actions.schedule`) (same docs).
8. **Pitfalls:** `update` also allows delete (same docs).

## Contentful

1. **Expressed as** role policies with constraints on content type, tags (`metadata.tags`), fields and locales; no tree
   ([docs](https://www.contentful.com/developers/docs/tutorials/general/roles-via-api)). Tag rules are Premium
   ([docs](https://www.contentful.com/help/tags/content-permissions-with-tags/)).
2. **Inheritance:** none. "Allow policies expand ... Deny policies reduce that set", across all of a user's roles (API
   guide above).
3. **Moves:** n/a. Unconfirmed: whether an editor may remove the tag that brings an entry into scope.
4. **Creating:** "Create" can't be constrained by tags (tags doc above), and "anyone who can create content can set
   values on any path" (API guide above).
5. **Editor view:** read policies apply "whenever content is accessed or searched" (API guide above).
6. **References:** Unconfirmed.
7. **Publishing:** a separate action; "Only Administrators can create workflows and add to releases (in addition to
   Editor roles)" ([docs](https://www.contentful.com/help/roles/space-roles-and-permissions/)).
8. **Pitfalls:** creation can't be scoped by tag (4).

## Payload

1. **Expressed as** collection access functions returning a boolean or a `Where`
   ([docs](https://payloadcms.com/docs/access-control/collections)). A tree comes from the nested-docs plugin
   (`parent`, `breadcrumbs`, recursively updated) ([docs](https://payloadcms.com/docs/plugins/nested-docs)).
2. **Inheritance:** whatever the `Where` expresses (for example over breadcrumbs). Unconfirmed: a documented recipe.
3. **Moves:** an update; the `Where` is combined with the id and applied to the latest stored version, and `data` is only
   passed to the function ([source](https://github.com/payloadcms/payload/blob/main/packages/payload/src/collections/operations/updateByID.ts)),
   so the destination isn't checked unless the function reads `data.parent`.
4. **Creating:** create access returns a boolean only, given `data` (docs above).
5. **Editor view:** read's `Where` limits documents (docs above).
6. **References:** Unconfirmed.
7. **Publishing:** drafts' publishing is controlled by a constraint on `_status` in update access (docs above).
8. **Pitfalls:** 3.

## Directus

1. **Expressed as** policies with item permissions as filter rules, per action
   ([docs](https://directus.com/docs/guides/auth/access-control)).
2. **Inheritance:** none built in; item rules are OR'ed across policies, field permissions unioned (same).
3. **Moves:** an update. Item rules are checked on the stored items
   ([source](https://github.com/directus/directus/blob/main/api/src/permissions/modules/validate-access/lib/validate-item-access.ts)),
   and *validation* rules (AND'ed across policies) are checked against the payload
   ([source](https://github.com/directus/directus/blob/main/api/src/permissions/modules/process-payload/process-payload.ts)), so a
   rule can refuse moving an item out of scope.
4. **Creating:** validation and presets apply on create (docs above).
5. **Editor view / 6. References / 7. Publishing:** Unconfirmed beyond the above.
8. **Pitfalls:** scope by relation depth only (no recursive "under this parent"); Unconfirmed.

## Craft CMS 5

1. **Expressed as** per-section permissions (view, create, save, delete, and the "other users'" variants, drafts
   included) and per-site "Edit {site}" ([docs](https://craftcms.com/docs/5.x/system/user-management.html)). Nothing
   below a section.
2. **Inheritance:** n/a.
3. **Moves** within a structure: the endpoint requires `editStructure:{id}`
   ([source](https://github.com/craftcms/cms/blob/5.x/src/controllers/StructuresController.php)), which the session gets when the
   index is shown to someone with `saveEntries` on the section
   ([source](https://github.com/craftcms/cms/blob/5.x/src/elements/Entry.php),
   [source](https://github.com/craftcms/cms/blob/5.x/src/base/Element.php)); the moved entry's own
   rights (`savePeerEntries`) are not checked there.
4.–7. Section-level only (docs above).
8. **Pitfalls:** 3.

## WordPress

1. **Core:** capabilities per post type and ownership (`edit_pages`, `edit_others_pages`, `edit_published_pages`), no
   per-page or hierarchy scope ([docs](https://wordpress.org/documentation/article/roles-and-capabilities/)).
2. **PublishPress Permissions** (plugin) grants editing per page with "This Page" and "Sub-Pages" columns
   ([docs](https://publishpress.com/knowledge-base/page-editing-exception/)) and can limit which parent pages a role may
   choose ("Set as Parent", "Limit to selected Pages") ([docs](https://publishpress.com/knowledge-base/limit-post-category-parent/)).
   Unconfirmed: whether "Sub-Pages" covers pages created or moved under the parent later.

## AEM and Magnolia (JCR, path ACLs)

1. **Expressed as** ACEs on paths. AEM's actions: Read, Modify, Create, Delete, Read ACL, Edit ACL, Replicate, each "also
   applied to any child pages" ([docs](https://experienceleague.adobe.com/en/docs/experience-manager-65/content/security/security)).
   Magnolia's "Selected and sub nodes" becomes two patterns, `/path` and `/path/*`
   ([wiki](https://wiki-tunnel.magnolia-cms.com/display/DOCS57/Roles+and+access+control+lists)).
2. **Inheritance:** entries "inherited throughout the item hierarchy"; user principals before groups; the target node's
   entries before inherited ones ([Oak](https://jackrabbit.apache.org/oak/docs/security/permission/evaluation.html)). AEM:
   "Use Deny sparingly", since a Deny in one group can cancel another group's Allow depending on order (AEM docs above).
   Magnolia: the longest pattern wins (wiki above).
3. **Moves:** "same privileges as if the node to move would be removed and created ... (items in the subtree are not
   checked)" ([Oak](https://jackrabbit.apache.org/oak/docs/security/privilege/mappingtoprivileges.html)); add needs
   `jcr:addChildNodes` on the parent, removal `jcr:removeChildNodes` on the parent and `rep:removeNode` on the node
   ([Oak](https://jackrabbit.apache.org/oak/docs/security/privilege/mappingtoitems.html)). Chained moves in one session
   are only partly tracked ([Oak](https://jackrabbit.apache.org/oak/docs/security/permission.html)). AEM's move wizard
   unpublishes a published page, republishes it by default, and adjusts referencing pages
   ([docs](https://experienceleague.adobe.com/en/docs/experience-manager-cloud-service/content/sites/authoring/sites-console/managing-pages)).
4. **Creating:** `jcr:addChildNodes` on the parent (above).
5. **Editor view:** Read governs the page "and any child pages" (AEM docs above).
6. **References:** the move wizard's reference adjusting needs rights on the referencing pages; regional editors report
   failures ([community](https://experienceleaguecommunities.adobe.com/t5/adobe-experience-manager/issue-with-move-operation-permissions/m-p/743626), not official).
7. **Publishing:** Replicate per path, inherited (AEM docs above).
8. **Pitfalls:** order-dependent deny (2); unchecked subtrees on move (3).
