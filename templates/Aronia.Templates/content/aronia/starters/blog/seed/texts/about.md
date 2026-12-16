Loose Ends is an example: the writers are made up and so are their projects. Everything on the site comes from the seed plan, `seed/plan.yaml`, and its folder.

To make it yours, open the admin at `/admin`, edit the front page to rename the blog, and write a post. Search engines get the name from `SiteName` in `Program.cs`, so change it there too. Add a category under the front page and it is in the menu as soon as you publish it.

The content model is in the `Model` project, and each content type has a template in the `Cms` project's `Templates` folder. The colours, the type and the widths are at the top of `wwwroot/site.css`.
