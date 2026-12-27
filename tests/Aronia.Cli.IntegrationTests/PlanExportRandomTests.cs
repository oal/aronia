using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// A seeded random check of the two promises of <c>export --into</c> (docs/spec/08-agents.md#plans): an unchanged site
/// leaves the plan and its text files byte for byte the same, and after edits the plan applied to an empty database or
/// where it came from gives the exported content. Each round draws a random plan shape with every field kind, omitted,
/// null and empty fields, lists of random size, keys and types, shared components with and without keys, null lists
/// beside changed items, <c>$html</c>, links in Markdown, nested Markdown text files, random locale steps (an entry
/// created in nb with a set step without a locale, a non-localized field in nb), dotted paths, blobs without a name, a
/// renamed blob field, and earlier keys of renamed fields inside objects, lists of objects and components (and a
/// dotted path with an earlier nested key), which are written back under their current keys; applies it, exports it
/// under an actor that withholds personal data, edits one to three things
/// through the API (changing, removing, adding, reordering and duplicating items, filling left-out fields and emptying
/// them, clearing the only use of an image the plan makes with <c>$asset</c>, editing that image's fields, blob and
/// cleared blob, and adding a shared component to rich text), exports it, checks the form inside the fields touched and
/// untouched nodes and that no step carries an old and a new key of one field, applies it to a target host and the same
/// one, compares content (the <c>$asset</c>-made images included), and exports it once more. Its <c>set</c> steps stand
/// away from their <c>create</c> steps, sometimes two for one locale. It leaves out moved, new and deleted entries,
/// hand-written YAML and comments. <c>ARONIA_PROPERTY_ITERATIONS</c> sets the number of rounds (default 14) and
/// <c>ARONIA_PROPERTY_SEED</c> the seed (default 806).
/// </summary>
public sealed class PlanExportRandomTests
{
    private const string Namespace = "3c9e1d4a-7f2b-4a80-9c53-6e1b2d4f8a70";
    private const string RootId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    private static readonly string Blobs = MakeBlobs();

    private static string MakeBlobs()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-random-blobs-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        };
        return folder;
    }

    private static string Id(string ns, string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), key).ToString();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static readonly string DotSha = Sha(Convert.FromBase64String(Png));
    private static readonly string TwoSha = Sha(Convert.FromBase64String(Png2));
    private static volatile bool Withhold;

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 806;

    private static int Iterations => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var count) ? Math.Max(1, count) : 14;

    private static Task<AroniaTestHost> StartHostAsync() =>
        AroniaTestHost.StartAsync<RandomExportModel>(cms =>
        {
            cms.AddSite<DocsSite>().UseFileSystemBlobs(Blobs).UseNetVips();
            cms.Services.TransformActors(actor => Withhold ? actor with { WithholdsPersonalData = true } : actor);
        });

    /// <summary>The test model with every field kind on a two-locale article, a nested rich-text field and an object field on a component.</summary>
    private sealed class RandomExportModel : IContentModel
    {
        private const string Hash = "sha256:randomexport10000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var landing = types.Single(t => (string)t!["key"]! == "landingPage")!["fields"]!.AsArray();
            var article = types.Single(t => (string)t!["key"]! == "article")!;
            var articleFields = article["fields"]!.AsArray();
            foreach (var key in new[]
            {
                "tagline", "readingMinutes", "views", "rating", "featured", "opensAt", "eventStart", "price", "status",
                "keywords", "scores", "history", "alias", "location", "extra", "links",
            })
            {
                var copy = landing.OfType<JsonObject>().Single(f => (string?)f["key"] == key).DeepClone().AsObject();
                copy["localized"] = true;
                articleFields.Add(copy);
            }
            article["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "body")!["components"] = new JsonArray("faq", "hero");
            articleFields.Add(new JsonObject
            {
                ["key"] = "content", ["kind"] = "richText", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = true,
                ["default"] = EmptyDoc(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            var hero = types.Single(t => (string)t!["key"]! == "hero")!;
            var heroFields = hero["fields"]!.AsArray();
            heroFields.Add(new JsonObject
            {
                ["key"] = "attribution", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            heroFields.Add(new JsonObject
            {
                ["key"] = "words", ["kind"] = "list", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
                ["item"] = new JsonObject { ["kind"] = "text", ["format"] = null },
            });
            heroFields.Add(new JsonObject
            {
                ["key"] = "note", ["kind"] = "richText", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = EmptyDoc(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            heroFields.Add(new JsonObject
            {
                ["key"] = "raw", ["kind"] = "json", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            heroFields.Add(new JsonObject
            {
                ["key"] = "meta", ["kind"] = "object", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
                ["constraints"] = new JsonObject(), ["builtIn"] = false, ["object"] = "SeoMeta",
            });
            heroFields.OfType<JsonObject>().Single(f => (string?)f["key"] == "headline")!["renamedFrom"] = new JsonArray("oldHeadline");
            var seoMetaTitle = manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray()
                .OfType<JsonObject>().Single(f => (string?)f["key"] == "title");
            if (seoMetaTitle["renamedFrom"] is null)
            {
                seoMetaTitle["renamedFrom"] = new JsonArray("metaTitle");
            }
            var image = types.Single(t => (string)t!["key"]! == "image")!;
            var imageFields = image["fields"]!.AsArray();
            imageFields.OfType<JsonObject>().Single(f => (string?)f["key"] == "blob")!["renamedFrom"] = new JsonArray("oldBlob");
            imageFields.Add(new JsonObject
            {
                ["key"] = "privateNote", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["personalData"] = true,
            });
            var linkFieldsManifest = manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray();
            linkFieldsManifest.Add(new JsonObject
            {
                ["key"] = "remark", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["renamedFrom"] = new JsonArray("oldRemark"),
            });
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    private static JsonObject EmptyDoc() => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(),
    };

    private static JsonObject Paragraph(string text) => new()
    {
        ["type"] = "paragraph",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    private static JsonObject Doc(params JsonNode[] content) => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(content),
    };

    private static JsonObject Component(string type, string? key, JsonObject fields)
    {
        var component = new JsonObject { ["type"] = type, ["fields"] = fields };
        if (key is not null)
        {
            component["key"] = key;
        }
        return component;
    }

    /// <summary>A seeded plan with a random shape: omitted, null and empty fields, lists sized and keyed at random, local steps at random and every value form.</summary>
    private static JsonObject Plan(Random random, string ns, string tag)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string NewKey(string prefix)
        {
            string key;
            do
            {
                key = prefix + random.Next(100, 9999);
            }
            while (!keys.Add(key));
            return key;
        }
        string? OptionalKey(string prefix) => random.Next(0, 2) == 0 ? NewKey(prefix) : null;
        bool Chance(double p) => random.NextDouble() < p;
        T Pick<T>(params T[] options) => options[random.Next(options.Length)];

        JsonObject LinkValue()
        {
            if (Chance(0.4))
            {
                return new JsonObject { ["kind"] = "external", ["href"] = Pick("https://example.com/a", "https://example.org/b?x=1") };
            }
            var reference = Chance(0.7)
                ? new JsonObject { ["$key"] = Pick("art-json", "art-md", "front") }
                : new JsonObject { ["id"] = Id(ns, Pick("art-json", "art-md")) };
            var link = new JsonObject { ["kind"] = "internal", ["ref"] = reference };
            if (Chance(0.7)) link["anchor"] = Pick("team", "#team", "", null);
            if (Chance(0.7)) link["query"] = Pick("tab=2", "?tab=2", "", null);
            return link;
        }

        JsonObject RichDoc(bool withComponent)
        {
            var content = new JsonArray(Paragraph("Body " + random.Next(0, 100)));
            if (withComponent)
            {
                content.Add(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject
                    {
                        ["key"] = NewKey("b"),
                        ["componentType"] = "hero",
                        ["fields"] = new JsonObject
                        {
                            ["headline"] = "In text " + random.Next(0, 100),
                            ["attribution"] = null,
                            ["meta"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
                        },
                    },
                });
            }
            return new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = content,
            };
        }

        JsonObject? RichValue(bool allowOmit, bool allowComponent, string prefix)
        {
            var forms = new List<Func<JsonObject>>();
            if (allowComponent)
            {
                forms.Add(() => RichDoc(withComponent: true));
                forms.Add(() => new JsonObject { ["$markdown"] = "@texts/" + prefix + "-object.md" });
            }
            forms.Add(() => RichDoc(withComponent: false));
            forms.Add(() => new JsonObject { ["$markdown"] = "Text " + random.Next(0, 100) + " with [a link](aronia:$art-md)." });
            forms.Add(() => new JsonObject { ["$markdown"] = "@texts/" + prefix + ".md" });
            forms.Add(() => new JsonObject { ["$html"] = "<p>Hello <strong>HTML</strong> " + random.Next(0, 100) + ".</p>" });
            forms.Add(() => new JsonObject { ["$html"] = "@texts/" + prefix + ".html" });
            if (allowOmit && Chance(0.35))
            {
                return null;
            }
            return forms[random.Next(forms.Count)]();
        }

        JsonNode? JsonEdit()
        {
            var roll = random.Next(0, 5);
            return roll switch
            {
                0 => null,
                1 => new JsonObject(),
                2 => new JsonArray(),
                3 => new JsonObject { ["a"] = 1, ["b"] = null, ["s"] = "" },
                _ => new JsonObject
                {
                    ["a"] = random.Next(0, 2) == 0 ? 1 : 0,
                    ["b"] = random.Next(0, 2) == 0 ? null : "b",
                    ["nested"] = new JsonObject
                    {
                        ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a", ["url"] = "https://example.com/a" },
                        ["empty"] = new JsonArray(),
                        ["zero"] = random.Next(0, 2) == 0 ? 0 : 1,
                        ["obj"] = new JsonObject(),
                    },
                    ["list"] = new JsonArray(1, null, "x"),
                },
            };
        }

        JsonObject HeroFields(bool allowNote, bool allowWordsNull, string? noteFile)
        {
            var fields = new JsonObject
            {
                ["headline"] = "Headline " + random.Next(0, 100),
            };
            if (Chance(0.5))
            {
                fields["attribution"] = Chance(0.4) ? null : "By " + random.Next(0, 50);
            }
            if (allowWordsNull && Chance(0.5))
            {
                fields["words"] = Chance(0.5) ? null : new JsonArray("a", "b");
            }
            if (allowWordsNull && Chance(0.2))
            {
                fields["words"] = new JsonArray();
            }
            if (allowNote)
            {
                if (Chance(0.3))
                {
                    fields["note"] = noteFile is not null
                        ? new JsonObject { ["$markdown"] = noteFile }
                        : new JsonObject { ["$markdown"] = "Note _text_ " + random.Next(0, 50) };
                }
                else if (Chance(0.2))
                {
                    fields["note"] = EmptyDoc();
                }
            }
            if (Chance(0.4))
            {
                fields["meta"] = new JsonObject
                {
                    ["title"] = Chance(0.5) ? null : "Meta " + random.Next(0, 50),
                    ["noIndex"] = Chance(0.5),
                    ["robots"] = null,
                };
            }
            if (Chance(0.3))
            {
                fields["raw"] = JsonEdit();
            }
            if (Chance(0.2))
            {
                fields["callToAction"] = LinkValue();
            }
            return fields;
        }

        JsonArray FaqItems()
        {
            var items = new JsonArray();
            var count = random.Next(1, 3);
            for (var i = 0; i < count; i++)
            {
                var fields = new JsonObject
                {
                    ["question"] = "Why " + random.Next(0, 100) + "?",
                    ["answer"] = Chance(0.4)
                        ? new JsonObject { ["$markdown"] = "@texts/nested.md" }
                        : DeriveDoc("Answer " + random.Next(0, 100)),
                };
                items.Add(Component("faqItem", Chance(0.5) ? NewKey("i") : null, fields));
            }
            return items;
        }

        JsonObject FaqEnvelope(string? key, JsonArray items) => Component("faq", key, new JsonObject { ["items"] = items });

        JsonArray Sections(bool rich)
        {
            var items = new JsonArray();
            if (rich)
            {
                items.Add(new JsonObject { ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = new JsonObject { ["$key"] = "sharedh" } } });
                if (Chance(0.6))
                {
                    items.Add(new JsonObject { ["type"] = "hero", ["key"] = NewKey("s"), ["sys"] = new JsonObject { ["ref"] = new JsonObject { ["$key"] = "sharedh" } } });
                }
                var nullFields = HeroFields(allowNote: false, allowWordsNull: false, noteFile: null);
                nullFields["words"] = null;
                items.Add(Component("hero", NewKey("n"), nullFields));
                items.Add(FaqEnvelope(Chance(0.5) ? NewKey("f") : null, FaqItems()));
                var extra = random.Next(0, 3);
                for (var i = 0; i < extra; i++)
                {
                    if (Chance(0.3))
                    {
                        items.Add(new JsonObject { ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = new JsonObject { ["$key"] = "sharedh" } } });
                    }
                    else if (Chance(0.5))
                    {
                        items.Add(Component("hero", OptionalKey("x"), HeroFields(true, true, Chance(0.4) ? "@texts/nested.md" : null)));
                    }
                    else
                    {
                        items.Add(FaqEnvelope(OptionalKey("x"), FaqItems()));
                    }
                }
            }
            else
            {
                var count = random.Next(0, 4);
                for (var i = 0; i < count; i++)
                {
                    if (Chance(0.25))
                    {
                        var sharedItem = new JsonObject
                        {
                            ["type"] = "hero",
                            ["sys"] = new JsonObject { ["ref"] = new JsonObject { ["$key"] = "sharedh" } },
                        };
                        if (Chance(0.5))
                        {
                            sharedItem["key"] = NewKey("x");
                        }
                        items.Add(sharedItem);
                    }
                    else if (Chance(0.5))
                    {
                        items.Add(Component("hero", OptionalKey("x"), HeroFields(true, true, null)));
                    }
                    else
                    {
                        items.Add(FaqEnvelope(OptionalKey("x"), FaqItems()));
                    }
                }
            }
            return items;
        }

        JsonObject ArticleFields(string key, string slug, bool richSections)
        {
            var fields = new JsonObject
            {
                ["slug"] = slug,
                ["heading"] = key + " " + random.Next(0, 100),
                ["publishedOn"] = Pick("2026-01-02", "2026-02-03", "2026-03-04"),
                ["author"] = Chance(0.5)
                    ? new JsonObject { ["$key"] = Pick("kari", "ola") }
                    : new JsonObject { ["id"] = Id(ns, Pick("kari", "ola")) },
            };
            if (Chance(0.8)) fields["summary"] = Chance(0.3) ? null : Chance(0.3) ? "" : "Summary " + random.Next(0, 50);
            if (Chance(0.4)) fields["hero"] = PickAsset();
            if (Chance(0.8))
            {
                if (RichValue(true, allowComponent: true, key + "-body") is { } body) fields["body"] = body;
            }
            if (!richSections)
            {
                var roll = random.Next(0, 5);
                if (roll == 1) fields["sections"] = null;
                else if (roll == 2) fields["sections"] = new JsonArray();
                else if (roll >= 3) fields["sections"] = Sections(false);
            }
            else
            {
                fields["sections"] = Sections(true);
            }
            if (Chance(0.5))
            {
                fields["content"] = RichValue(false, allowComponent: false, key + "-content")!;
            }
            if (Chance(0.7))
            {
                if (JsonEdit() is { } extra) fields["extra"] = extra;
            }
            if (Chance(0.4)) fields["seo"] = new JsonObject
            {
                ["title"] = Chance(0.5) ? null : "SEO " + random.Next(0, 50),
                ["noIndex"] = Chance(0.5),
                ["robots"] = null,
            };
            if (Chance(0.4)) fields["social"] = Chance(0.4) ? null : new JsonObject
            {
                ["title"] = Chance(0.5) ? null : "Social",
                ["noIndex"] = Chance(0.5),
                ["robots"] = null,
            };
            if (Chance(0.4)) fields["feature"] = Chance(0.3) ? null : Component("hero", Chance(0.5) ? NewKey("g") : null, HeroFields(true, true, null));
            if (Chance(0.4)) fields["callToAction"] = Chance(0.2) ? null : LinkValue();
            if (Chance(0.5))
            {
                var links = new JsonArray();
                var count = random.Next(0, 3);
                for (var i = 0; i < count; i++)
                {
                    var linkFields = new JsonObject { ["label"] = "Link " + random.Next(0, 50) };
                    if (Chance(0.7)) linkFields["target"] = Chance(0.2) ? null : LinkValue();
                    if (Chance(0.7)) linkFields["remark"] = Chance(0.4) ? null : "Link remark " + random.Next(0, 50);
                    var item = new JsonObject { ["fields"] = linkFields };
                    if (Chance(0.5)) item["key"] = NewKey("l");
                    links.Add(item);
                }
                fields["links"] = links;
            }
            if (Chance(0.5)) fields["tags"] = Chance(0.2) ? null : Chance(0.2) ? new JsonArray() : new JsonArray(
                Chance(0.5) ? new JsonObject { ["$key"] = "tag-a" } : new JsonObject { ["id"] = Id(ns, "tag-two") });
            if (Chance(0.4)) fields["related"] = Chance(0.3) ? null : Chance(0.5)
                ? new JsonObject { ["$key"] = "art-md" }
                : new JsonObject { ["id"] = Id(ns, "art-json") };

            void Number(JsonObject target, string name, string[] values, bool nullable = false)
            {
                if (Chance(0.5)) target[name] = nullable && Chance(0.4) ? null : JsonNode.Parse(Pick(values));
            }
            if (Chance(0.5)) fields["tagline"] = Pick("Welcome", "Hello " + random.Next(0, 50), "");
            Number(fields, "readingMinutes", ["0", "5", "120"]);
            Number(fields, "views", ["0", "120", "9000"]);
            Number(fields, "rating", ["1.50", "0", "2.5"], nullable: true);
            if (Chance(0.4)) fields["featured"] = Chance(0.5);
            if (Chance(0.5)) fields["opensAt"] = Chance(0.3) ? null : Pick("09:30", "10:15:30.500", "10:15");
            if (Chance(0.5)) fields["eventStart"] = Chance(0.3) ? null : Pick("2026-01-02T03:04:05+01:00", "2026-01-02T03:04:05Z");
            if (Chance(0.5)) fields["price"] = Pick("0", "1.50", "12.340", "0.5");
            if (Chance(0.5)) fields["status"] = Pick("draft", "published", "live", "inReview");
            if (Chance(0.5)) fields["keywords"] = Chance(0.2) ? null : Chance(0.3) ? new JsonArray() : new JsonArray("one", "two");
            if (Chance(0.5)) fields["scores"] = Chance(0.2) ? null : Chance(0.3) ? new JsonArray() : new JsonArray(1, 2);
            if (Chance(0.5)) fields["history"] = Chance(0.2) ? null : Chance(0.3) ? new JsonArray() : new JsonArray("live", "draft");
            if (Chance(0.5)) fields["alias"] = Chance(0.3) ? null : "alias-" + random.Next(0, 50);
            if (Chance(0.4)) fields["location"] = Chance(0.3) ? null : new JsonObject { ["lat"] = 59.9, ["lng"] = 10.7 };
            return fields;
        }

        JsonObject PickAsset()
        {
            var roll = random.Next(0, 7);
            if (roll <= 2)
            {
                JsonNode value = roll switch
                {
                    0 => JsonValue.Create("@files/dot.png")!,
                    1 => new JsonObject { ["sha256"] = DotSha },
                    _ => JsonValue.Create(DotSha)!,
                };
                var asset = new JsonObject { ["$asset"] = value, ["alt"] = "Dot" };
                if (Chance(0.7))
                {
                    asset["privateNote"] = "Asset note " + random.Next(0, 50);
                }
                return asset;
            }
            return roll <= 4
                ? new JsonObject { ["$key"] = "pic" }
                : new JsonObject { ["id"] = Id(ns, "pic") };
        }

        JsonObject DeriveDoc(string text) => Doc(Paragraph(text));

        var author = new JsonObject { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = "Kari " + tag } };
        var authorTwo = new JsonObject { ["create"] = "author", ["key"] = "ola", ["fields"] = new JsonObject { ["name"] = "Ola " + tag } };
        var tagOne = new JsonObject { ["create"] = "tag", ["key"] = "tag-a", ["fields"] = new JsonObject { ["label"] = "Tag A " + tag } };
        var tagTwo = new JsonObject { ["create"] = "tag", ["id"] = Id(ns, "tag-two"), ["fields"] = new JsonObject { ["label"] = "Tag Two " + tag } };
        JsonObject CreateBlob()
        {
            if (Chance(0.35))
            {
                return new JsonObject { ["sha256"] = DotSha };
            }
            var blob = new JsonObject { ["$blob"] = "@files/dot.png" };
            if (Chance(0.7)) blob["name"] = "dot.png";
            if (Chance(0.7)) blob["focalPoint"] = new JsonObject { ["x"] = 0.25 + random.Next(0, 3) * 0.25, ["y"] = 0.25 + random.Next(0, 3) * 0.25 };
            return blob;
        }
        var imageFields = new JsonObject { [Chance(0.5) ? "oldBlob" : "blob"] = CreateBlob() };
        if (Chance(0.7)) imageFields["alt"] = "Dot " + random.Next(0, 3);
        if (Chance(0.3)) imageFields["caption"] = Chance(0.4) ? null : "A caption";
        imageFields["privateNote"] = "Image note " + random.Next(0, 50);
        var image = new JsonObject { ["create"] = "image", ["key"] = "pic", ["fields"] = imageFields };
        var sharedFields = new JsonObject { ["headline"] = "Shared " + random.Next(0, 100) };
        if (Chance(0.5)) sharedFields["attribution"] = Chance(0.3) ? null : "By shared";
        if (Chance(0.5)) sharedFields["words"] = null;
        if (Chance(0.4)) sharedFields["raw"] = JsonEdit();
        var shared = new JsonObject { ["create"] = "hero", ["key"] = "sharedh", ["fields"] = sharedFields };
        var root = new JsonObject
        {
            ["create"] = "landingPage",
            ["key"] = "front",
            ["id"] = RootId,
            ["site"] = "docs",
            ["fields"] = new JsonObject { ["slug"] = "front-" + tag, ["title"] = "Front " + tag, ["publishedOn"] = "2026-01-01" },
        };

        var articles = new List<string> { "art-json", "art-md", "art-file", "art-obj" };
        var articleFields = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var key in articles)
        {
            articleFields[key] = ArticleFields(key, key + "-" + tag, richSections: key == "art-json");
        }
        if (!articleFields.Values.Any(f => !f.ContainsKey("content")))
        {
            var removeFrom = articleFields[Pick("art-md", "art-file", "art-obj")];
            removeFrom.Remove("content");
        }
        if (articleFields["art-json"]["content"] is not null) articleFields["art-json"].Remove("content");
        // One image made only with $asset, used by one field: the last use can go away and an edit to it can be carried.
        articleFields["art-json"]["hero"] = new JsonObject
        {
            ["$asset"] = "@files/two.png", ["alt"] = "Only", ["privateNote"] = "Only note " + random.Next(0, 50),
        };
        if (articleFields["art-json"]["seo"] is not JsonObject)
        {
            articleFields["art-json"]["seo"] = new JsonObject
            {
                ["title"] = "SEO " + random.Next(0, 50), ["noIndex"] = false, ["robots"] = null,
            };
        }

        var createLocales = articles.ToDictionary(k => k, k => k == "art-obj" ? "nb" : k != "art-json" && Chance(0.35) ? "nb" : "en");
        var localeArticles = articles.Where(k => createLocales[k] == "en" && Chance(0.5)).ToList();
        if (!localeArticles.Contains("art-json"))
        {
            localeArticles.Add("art-json");
        }
        if (localeArticles.Count == 1 && articles.Any(k => createLocales[k] == "en" && k != "art-json"))
        {
            localeArticles.Add(Pick([.. articles.Where(k => createLocales[k] == "en" && k != "art-json")]));
        }
        var steps = new JsonArray();
        var localeSteps = new List<JsonObject>();
        void AddArticle(string key)
        {
            var fields = articleFields[key];
            var createLocale = createLocales[key];
            steps.Add(new JsonObject
            {
                ["create"] = "article",
                ["key"] = key,
                ["site"] = "docs",
                ["parent"] = new JsonObject { ["$key"] = "front" },
                ["locale"] = createLocale,
                ["fields"] = fields,
            });
            if (createLocale == "nb")
            {
                localeSteps.Add(new JsonObject
                {
                    ["set"] = new JsonObject { ["$key"] = key },
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = key + "-en-" + tag,
                        ["heading"] = key + " engelsk " + random.Next(0, 100),
                    },
                });
                return;
            }
            if (!localeArticles.Contains(key))
            {
                return;
            }
            var localized = new JsonObject
            {
                ["slug"] = key + "-nb-" + tag,
                ["heading"] = key + " norsk " + random.Next(0, 100),
                ["author"] = Chance(0.5) ? new JsonObject { ["$key"] = Pick("kari", "ola") } : new JsonObject { ["id"] = Id(ns, Pick("kari", "ola")) },
            };
            if (Chance(0.5)) localized["summary"] = Chance(0.4) ? null : "Sammendrag";
            if (Chance(0.5)) localized["body"] = Chance(0.5)
                ? new JsonObject { ["$markdown"] = "Norsk _tekst_ " + random.Next(0, 100) + "." }
                : Doc(Paragraph("Norsk " + random.Next(0, 100)));
            if (Chance(0.4)) localized["content"] = new JsonObject { ["$markdown"] = "Norsk innhold " + random.Next(0, 100) + "." };
            if (Chance(0.5)) localized["extra"] = JsonEdit() ?? new JsonObject { ["nb"] = true, ["null"] = null };
            if (Chance(0.4)) localized["keywords"] = new JsonArray("norsk");
            if (Chance(0.4)) localized["price"] = Pick("2.50", "0", "1.0");
            if (Chance(0.4)) localized["status"] = Pick("draft", "published", "live");
            if (Chance(0.3)) localized["publishedOn"] = Pick("2026-02-03", "2026-03-04");
            localeSteps.Add(new JsonObject
            {
                ["set"] = new JsonObject { ["$key"] = key },
                ["locale"] = "nb",
                ["fields"] = localized,
            });
        }

        steps.Add(root);
        steps.Add(author);
        steps.Add(authorTwo);
        steps.Add(tagOne);
        steps.Add(tagTwo);
        steps.Add(image);
        steps.Add(shared);
        foreach (var key in articles)
        {
            AddArticle(key);
        }
        localeSteps.Add(new JsonObject
        {
            ["set"] = new JsonObject { ["$key"] = "art-json" },
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["seo.title"] = "Path " + random.Next(0, 100) },
        });
        // Sometimes two set steps for one entry and locale, so their values together and their places are kept.
        var nbSteps = localeSteps.Where(s => (string?)s["locale"] == "nb").ToList();
        if (nbSteps.Count > 0 && Chance(0.5))
        {
            var first = nbSteps[random.Next(nbSteps.Count)];
            var secondFields = new JsonObject { ["heading"] = "Senere " + random.Next(0, 100) };
            if (Chance(0.3))
            {
                secondFields["summary"] = "Senere sammendrag " + random.Next(0, 100);
            }
            localeSteps.Add(new JsonObject
            {
                ["set"] = first["set"]?.DeepClone(),
                ["locale"] = "nb",
                ["fields"] = secondFields,
            });
        }
        foreach (var setStep in localeSteps.OrderBy(_ => random.Next()))
        {
            steps.Add(setStep);
        }
        // Sometimes a set step about the image made only with $asset: its fields and blob are written there too.
        if (Chance(0.85))
        {
            var onlyAsset = Id(ns, "asset:" + TwoSha);
            var setFields = new JsonObject();
            if (Chance(0.85))
            {
                setFields["alt"] = "Set " + random.Next(0, 3);
            }
            if (Chance(0.4))
            {
                setFields["caption"] = Chance(0.25) ? null : "Set caption " + random.Next(0, 50);
            }
            if (Chance(0.5))
            {
                setFields["privateNote"] = "Set note " + random.Next(0, 50);
            }
            JsonObject setBlob;
            if (Chance(0.35))
            {
                setBlob = new JsonObject { ["sha256"] = TwoSha };
            }
            else
            {
                setBlob = new JsonObject { ["$blob"] = "@files/two.png" };
                if (Chance(0.5))
                {
                    setBlob["name"] = "two-set.png";
                }
                if (Chance(0.6))
                {
                    setBlob["focalPoint"] = new JsonObject { ["x"] = 0.25 + random.Next(0, 3) * 0.25, ["y"] = 0.25 + random.Next(0, 3) * 0.25 };
                }
            }
            setFields[Chance(0.5) ? "oldBlob" : "blob"] = setBlob;
            steps.Add(new JsonObject { ["set"] = onlyAsset, ["fields"] = setFields });
            if (Chance(0.35))
            {
                var localizedFields = new JsonObject();
                if (Chance(0.8))
                {
                    localizedFields["alt"] = "Satt " + random.Next(0, 3);
                }
                if (Chance(0.5))
                {
                    localizedFields["caption"] = "Satt tekst " + random.Next(0, 50);
                }
                if (localizedFields.Count > 0)
                {
                    steps.Add(new JsonObject { ["set"] = onlyAsset, ["locale"] = "nb", ["fields"] = localizedFields });
                }
            }
        }
        return new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = ns,
            ["changeset"] = new JsonObject { ["title"] = "Random export " + random.Next(0, 10000) },
            ["publish"] = true,
            ["steps"] = steps,
        };
    }

    /// <summary>The plan's nested fields under their earlier keys, as a plan written before those fields were renamed has them.</summary>
    private static JsonObject OldNestedKeys(JsonObject plan, string ns)
    {
        var manifest = JsonNode.Parse(RandomExportModel.Model.ManifestJson)!.AsObject();
        var types = manifest["types"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(t => (string)t["key"]!, t => t["fields"]!.AsArray().OfType<JsonObject>().ToList(), StringComparer.Ordinal);
        var objects = manifest["objects"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(o => (string)o["name"]!, o => o["fields"]!.AsArray().OfType<JsonObject>().ToList(), StringComparer.Ordinal);
        static string? Text(JsonNode? node) =>
            node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;
        JsonObject? FieldOf(List<JsonObject>? definitions, string name) =>
            definitions?.FirstOrDefault(f => (string?)f["key"] == name)
            ?? definitions?.FirstOrDefault(f => f["renamedFrom"] is JsonArray renamed && renamed.Any(k => (string?)k == name));
        string OldName(JsonObject definition) =>
            definition["renamedFrom"] is JsonArray renamed && renamed.Count > 0 ? (string)renamed[0]! : (string)definition["key"]!;
        string OldPath(List<JsonObject>? definitions, string key)
        {
            var end = key.IndexOfAny(['.', '[']);
            var head = end < 0 ? key : key[..end];
            var definition = FieldOf(definitions, head);
            if (definition is null || end < 0 || key[end] != '.')
            {
                return key;
            }
            var builder = new System.Text.StringBuilder(head);
            foreach (var name in key[(end + 1)..].Split('.'))
            {
                if (definition["object"] is not JsonValue objectName || !objects.TryGetValue((string)objectName!, out var fields)
                    || FieldOf(fields, name) is not { } child)
                {
                    return key;
                }
                builder.Append('.').Append(OldName(child));
                definition = child;
            }
            return builder.ToString();
        }
        JsonNode? OldValue(JsonNode? value, JsonObject definition)
        {
            var kind = (string?)definition["kind"];
            if (kind == "object" && value is JsonObject objectValue
                && definition["object"] is JsonValue objectName && objects.TryGetValue((string)objectName!, out var fields))
            {
                return OldFields(objectValue, fields);
            }
            if (kind is "component" or "components" && definition["components"] is JsonArray allowed)
            {
                JsonObject Envelope(JsonObject envelope)
                {
                    var result = new JsonObject();
                    foreach (var (name, child) in envelope)
                    {
                        result[name] = name == "fields" && child is JsonObject componentFields
                            && Text(envelope["type"]) is { } typeName && types.TryGetValue(typeName, out var typeFields)
                            ? OldFields(componentFields, typeFields)
                            : child?.DeepClone();
                    }
                    return result;
                }
                return kind == "component"
                    ? value is JsonObject one ? Envelope(one) : value?.DeepClone()
                    : value is JsonArray many ? new JsonArray([.. many.Select(item => item is JsonObject one ? Envelope(one) : item?.DeepClone())]) : value?.DeepClone();
            }
            if (kind == "objects" && value is JsonArray items
                && definition["object"] is JsonValue itemObject && objects.TryGetValue((string)itemObject!, out var itemFields))
            {
                return new JsonArray([.. items.Select(item =>
                {
                    if (item is not JsonObject entry)
                    {
                        return item?.DeepClone();
                    }
                    var result = new JsonObject();
                    foreach (var (name, child) in entry)
                    {
                        result[name] = name == "fields" && child is JsonObject fields ? OldFields(fields, itemFields) : child?.DeepClone();
                    }
                    return result;
                })]);
            }
            return kind == "richText" ? OldRich(value) : value?.DeepClone();
        }
        JsonObject OldFields(JsonObject source, List<JsonObject>? definitions)
        {
            var result = new JsonObject();
            foreach (var (name, child) in source)
            {
                var definition = FieldOf(definitions, name);
                if (definition is null)
                {
                    result[name] = child?.DeepClone();
                }
                else
                {
                    result[OldName(definition)] = OldValue(child, definition);
                }
            }
            return result;
        }
        JsonNode? OldRich(JsonNode? node)
        {
            if (node is JsonArray array)
            {
                return new JsonArray([.. array.Select(OldRich)]);
            }
            if (node is not JsonObject obj)
            {
                return node?.DeepClone();
            }
            if (Text(obj["componentType"]) is { } componentType && obj["fields"] is JsonObject fields && types.TryGetValue(componentType, out var definitions))
            {
                var result = new JsonObject();
                foreach (var (name, child) in obj)
                {
                    result[name] = name == "fields" ? OldFields(fields, definitions) : OldRich(child);
                }
                return result;
            }
            return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, OldRich(p.Value))));
        }
        var clone = (JsonObject)plan.DeepClone();
        var typeOf = clone["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null)
            .Select(s => (Id: EntryIdOf(s, ns), Type: (string)s["create"]!)).ToDictionary(p => p.Id, p => p.Type, StringComparer.OrdinalIgnoreCase);
        foreach (var step in clone["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["fields"] is JsonObject))
        {
            if (!typeOf.TryGetValue(EntryIdOf(step, ns), out var typeKey) || !types.TryGetValue(typeKey, out var definitions))
            {
                continue;
            }
            var fields = (JsonObject)step["fields"]!;
            var result = new JsonObject();
            foreach (var (name, value) in fields)
            {
                var definition = FieldOf(definitions, name.Split('.', '[')[0]);
                result[OldPath(definitions, name)] = definition is null ? value?.DeepClone() : OldValue(value, definition);
            }
            step["fields"] = result;
        }
        return clone;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task UpdateAsync(AroniaTestHost host, string entry, JsonObject set, string? locale, CancellationToken ct)
    {
        var input = new JsonObject { ["target"] = "shared", ["set"] = set };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        using var response = await host.Authoring.PatchAsync($"entries/{Uri.EscapeDataString(entry)}", Json(input), ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task PublishAsync(AroniaTestHost host, string[] entries, CancellationToken ct)
    {
        foreach (var entry in entries.Distinct(StringComparer.Ordinal))
        {
            var path = $"entries/{Uri.EscapeDataString(entry)}/publish";
            using var first = await host.Authoring.PostAsync(path, Json(new JsonObject()), ct);
            if (first.IsSuccessStatusCode)
            {
                continue;
            }
            if (!first.Headers.TryGetValues("Aronia-Confirm-Token", out var tokens))
            {
                Assert.Fail(await first.Content.ReadAsStringAsync(ct));
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(new JsonObject()) };
            request.Headers.Add("Aronia-Confirm-Token", tokens.First());
            using var response = await host.Authoring.SendAsync(request, ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        }
    }

    private static async Task<JsonObject> GetAsync(AroniaTestHost host, string id, string? locale, CancellationToken ct)
    {
        var path = $"entries/{Uri.EscapeDataString(id)}" + (locale is null ? "" : $"?locale={Uri.EscapeDataString(locale)}");
        return JsonNode.Parse(await host.Authoring.GetStringAsync(path, ct))!.AsObject();
    }

    private static async Task<Dictionary<string, byte[]>> SnapshotAsync(string folder, string plan)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [plan] = await File.ReadAllBytesAsync(plan) };
        var texts = Path.Combine(folder, "texts");
        if (Directory.Exists(texts))
        {
            foreach (var file in Directory.EnumerateFiles(texts, "*", SearchOption.AllDirectories))
            {
                files[file] = await File.ReadAllBytesAsync(file);
            }
        }
        return files;
    }

    private static async Task AssertSameAsync(string what, Dictionary<string, byte[]> before, string folder, string plan, CancellationToken ct)
    {
        var after = await SnapshotAsync(folder, plan);
        Assert.True(before.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(after.Keys),
            $"{what}: files differ: {string.Join(", ", before.Keys.Order(StringComparer.Ordinal))} vs {string.Join(", ", after.Keys.Order(StringComparer.Ordinal))}");
        foreach (var (path, bytes) in before)
        {
            Assert.True(after.TryGetValue(path, out var now), $"{what}: '{path}' is missing");
            Assert.True(bytes.AsSpan().SequenceEqual(now), $"{what}: '{path}' changed\n{System.Text.Encoding.UTF8.GetString(bytes)}\n---\n{System.Text.Encoding.UTF8.GetString(now!)}");
        }
    }

    private const int ActionCount = 23;

    /// <summary>
    /// Edits one to three things at random through the API: the top-level fields it touched, the item keys the edits wrote
    /// and the <c>$markdown</c> values they replaced with JSON on purpose.
    /// </summary>
    private static async Task<(HashSet<(string Entry, string Locale, string Field)> Touched, HashSet<string> Keys, HashSet<string> ReplacedMarkdown)> EditAsync(
        AroniaTestHost host, Random random, Random shuffle, string ns, string uploadedSha, string dotSha, JsonObject planBefore, List<int> deck, CancellationToken ct)
    {
        var artJson = Id(ns, "art-json");
        var artMd = Id(ns, "art-md");
        var artFile = Id(ns, "art-file");
        var artObj = Id(ns, "art-obj");
        var image = Id(ns, "pic");
        var onlyAsset = Id(ns, "asset:" + uploadedSha);
        var rootId = RootId;
        var shared = Id(ns, "sharedh");
        var articles = new[] { artJson, artMd, artFile, artObj };
        var touchedFields = new HashSet<(string, string, string)>();
        var editKeys = new HashSet<string>(StringComparer.Ordinal);
        var replacedMarkdown = new HashSet<string>(StringComparer.Ordinal);
        bool Chance(double p) => random.NextDouble() < p;
        T Pick<T>(params T[] options) => options[random.Next(options.Length)];

        JsonObject? CreateFields(string key) => planBefore["steps"]!.AsArray().OfType<JsonObject>()
            .FirstOrDefault(s => s["create"] is not null && s["key"] is JsonValue k && k.TryGetValue<string>(out var name) && name == key)?["fields"] as JsonObject;
        JsonNode? PlanField(string entryId, string field)
        {
            foreach (var step in planBefore["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null))
            {
                var id = step["key"] is JsonValue key && key.TryGetValue<string>(out var named) ? Id(ns, named) : (string?)step["id"];
                if (string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase) && step["fields"] is JsonObject fields
                    && fields.TryGetPropertyValue(field, out var value))
                {
                    return value;
                }
            }
            return null;
        }
        string? NullWordsKey()
        {
            if (CreateFields("art-json")?["sections"] is not JsonArray sections)
            {
                return null;
            }
            return sections.OfType<JsonObject>().FirstOrDefault(i => i["fields"] is JsonObject f && f.ContainsKey("words") && f["words"] is null
                && i["key"] is JsonValue k && k.TryGetValue<string>(out _))?["key"]?.GetValue<string>();
        }
        var nullKey = NullWordsKey();
        var missingContent = articles.Where(id => CreateFields((string?)id == artJson ? "art-json" : (string?)id == artMd ? "art-md" : (string?)id == artFile ? "art-file" : "art-obj") is { } fields && !fields.ContainsKey("content")).ToList();
        if (missingContent.Count == 0)
        {
            missingContent.Add(artJson);
        }

        var modelTypes = JsonNode.Parse(RandomExportModel.Model.ManifestJson)!.AsObject()["types"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(t => (string)t["key"]!, t => t["fields"]!.AsArray().OfType<JsonObject>().ToList(), StringComparer.Ordinal);
        string? TypeOf(string entry) => planBefore["steps"]!.AsArray().OfType<JsonObject>()
            .Where(s => s["create"] is not null && string.Equals(EntryIdOf(s, ns), entry, StringComparison.OrdinalIgnoreCase))
            .Select(s => (string?)s["create"]).FirstOrDefault();
        async Task<JsonObject> ReadFields(string id)
        {
            var read = await GetAsync(host, id, null, ct);
            return (JsonObject)read["fields"]!.DeepClone();
        }
        async Task Update(string entry, JsonObject set, string? locale = null)
        {
            var loc = locale ?? "en";
            foreach (var (path, _) in set)
            {
                var top = path.Split('.', '[')[0];
                touchedFields.Add((entry, loc, top));
                if (TypeOf(entry) is { } typeKey && modelTypes.TryGetValue(typeKey, out var definitions))
                {
                    var field = definitions.FirstOrDefault(f => (string?)f["key"] == top)
                        ?? definitions.FirstOrDefault(f => f["renamedFrom"] is JsonArray renamed && renamed.Any(k => (string?)k == top));
                    if (field is not null && (bool?)field["localized"] != true)
                    {
                        touchedFields.Add((entry, "en", top));
                        touchedFields.Add((entry, "nb", top));
                    }
                }
            }
            CollectKeys(set, editKeys);
            await UpdateAsync(host, entry, set, locale, ct);
        }
        void TouchAssetField(string field)
        {
            foreach (var locale in new[] { "en", "nb" })
            {
                touchedFields.Add((onlyAsset, locale, field));
                if (field == "blob")
                {
                    touchedFields.Add((onlyAsset, locale, "oldBlob"));
                }
            }
        }
        static bool Inline(JsonObject item) => !(item["sys"] is JsonObject sys && sys["ref"] is not null);
        static string? KeyOf(JsonObject item) => item["key"] is JsonValue k && k.TryGetValue<string>(out var key) ? key : null;
        string NewListKey() => "u" + random.Next(100000, 999999);
        JsonObject LinkForApi()
        {
            if (Chance(0.5))
            {
                return new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/edited" + random.Next(0, 9) };
            }
            var link = new JsonObject { ["kind"] = "internal", ["ref"] = Id(ns, Pick("art-md", "art-json")) };
            if (Chance(0.7)) link["anchor"] = "team";
            if (Chance(0.7)) link["query"] = "tab=2";
            return link;
        }
        JsonObject FreshJson()
        {
            return new JsonObject
            {
                ["a"] = 1,
                ["new" + random.Next(0, 1000)] = null,
                ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/json", ["url"] = "https://example.org/json" },
                ["empty"] = new JsonArray(),
                ["nested"] = new JsonObject { ["deep"] = new JsonArray(1, null, ""), ["obj"] = new JsonObject() },
            };
        }
        JsonObject NewSection()
        {
            var fields = new JsonObject { ["headline"] = "Added " + random.Next(0, 100) };
            if (Chance(0.5)) fields["words"] = null;
            return Component("hero", Chance(0.5) ? NewListKey() : null, fields);
        }
        JsonObject NewLinkItem()
        {
            var fields = new JsonObject { ["label"] = "Added " + random.Next(0, 100) };
            if (Chance(0.7)) fields["target"] = LinkForApi();
            var item = new JsonObject { ["fields"] = fields };
            if (Chance(0.5)) item["key"] = NewListKey();
            return item;
        }
        JsonObject NewFaqItem()
        {
            var item = Component("faqItem", Chance(0.5) ? NewListKey() : null, new JsonObject
            {
                ["question"] = "Added " + random.Next(0, 100) + "?",
                ["answer"] = Doc(Paragraph("Added answer.")),
            });
            return item;
        }
        bool ListOp(JsonArray list, int op, Func<JsonObject> make, Func<JsonObject, bool>? selectable = null)
        {
            var indexes = Enumerable.Range(0, list.Count).Where(i => list[i] is JsonObject o && (selectable is null || selectable(o))).ToList();
            if (op == 0)
            {
                if (indexes.Count == 0 || list.Count <= 1) return false;
                list.RemoveAt(indexes[random.Next(indexes.Count)]);
                return true;
            }
            if (op == 1)
            {
                list.Insert(random.Next(list.Count + 1), make());
                return true;
            }
            if (op == 2)
            {
                if (list.Count < 2) return false;
                var first = list[0]!.DeepClone();
                list.RemoveAt(0);
                list.Add(first);
                return true;
            }
            if (indexes.Count == 0) return false;
            var item = (JsonObject)list[indexes[random.Next(indexes.Count)]]!.DeepClone();
            if (Chance(0.5)) item["key"] = NewListKey();
            else item.Remove("key");
            if (item["fields"] is JsonObject itemFields && itemFields["items"] is JsonArray nested)
            {
                foreach (var child in nested.OfType<JsonObject>())
                {
                    child.Remove("key");
                }
            }
            list.Insert(random.Next(list.Count + 1), item);
            return true;
        }
        async Task<string> MutateList(int op, JsonArray list, string article, string field)
        {
            await Update(article, new JsonObject { [field] = list });
            return article;
        }
        async Task<string> MutateAnyList(int op)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var target = random.Next(0, 3);
                if (target == 0)
                {
                    var id = Pick(articles);
                    var fields = await ReadFields(id);
                    var sections = fields["sections"] is JsonArray current ? (JsonArray)current.DeepClone() : op == 1 ? new JsonArray() : null;
                    if (sections is not null)
                    {
                        if (ListOp(sections, op, NewSection, Inline))
                        {
                            return await MutateList(op, sections, id, "sections");
                        }
                    }
                }
                else if (target == 1)
                {
                    var id = Pick(articles);
                    var fields = await ReadFields(id);
                    var links = fields["links"] is JsonArray current ? (JsonArray)current.DeepClone() : op == 1 ? new JsonArray() : null;
                    if (links is not null)
                    {
                        if (ListOp(links, op, NewLinkItem))
                        {
                            return await MutateList(op, links, id, "links");
                        }
                    }
                }
                else
                {
                    var fields = await ReadFields(artJson);
                    if (fields["sections"] is JsonArray raw)
                    {
                        var sections = (JsonArray)raw.DeepClone();
                        var faq = sections.OfType<JsonObject>().FirstOrDefault(i => (string?)i["type"] == "faq" && i["fields"]?["items"] is JsonArray);
                        if (faq?["fields"]?["items"] is JsonArray itemsRaw)
                        {
                            var items = (JsonArray)itemsRaw.DeepClone();
                            if (ListOp(items, op, NewFaqItem))
                            {
                                faq["fields"]!["items"] = items;
                                return await MutateList(op, sections, artJson, "sections");
                            }
                        }
                    }
                }
            }
            var fallback = (JsonArray)((await ReadFields(artJson))["sections"] as JsonArray ?? new JsonArray()).DeepClone();
            if (fallback.Count == 0)
            {
                fallback.Add(NewSection());
            }
            else
            {
                ListOp(fallback, op == 0 ? 3 : op, NewSection);
            }
            return await MutateList(op, fallback, artJson, "sections");
        }

        JsonNode FillValue(string field) => field switch
        {
            "summary" => JsonValue.Create("Filled summary " + random.Next(0, 50)),
            "rating" => JsonValue.Create(1.5),
            "opensAt" => JsonValue.Create("09:30"),
            "eventStart" => JsonValue.Create("2026-01-02T03:04:05Z"),
            "alias" => JsonValue.Create("filled-" + random.Next(0, 50)),
            "location" => new JsonObject { ["lat"] = 59.9, ["lng"] = 10.7 },
            "keywords" => new JsonArray("filled"),
            "scores" => new JsonArray(7),
            "history" => new JsonArray("published"),
            "extra" => FreshJson(),
            "links" => new JsonArray(NewLinkItem()),
            "social" => new JsonObject { ["title"] = "Filled", ["noIndex"] = false, ["robots"] = null },
            "callToAction" => LinkForApi(),
            "tagline" => JsonValue.Create("Filled"),
            "readingMinutes" => JsonValue.Create(7),
            "views" => JsonValue.Create(77),
            "featured" => JsonValue.Create(true),
            "price" => JsonValue.Create("7.70"),
            "status" => JsonValue.Create("published"),
            "related" => JsonValue.Create(Id(ns, "art-md")),
            "hero" => JsonValue.Create(Id(ns, "pic")),
            "tags" => new JsonArray(Id(ns, "tag-a")),
            _ => throw new InvalidOperationException($"No filled value for {field}."),
        };
        JsonNode? EmptyValue(string field) => field switch
        {
            "summary" => Chance(0.5) ? null : JsonValue.Create(""),
            "rating" or "opensAt" or "eventStart" or "alias" or "location" or "social" or "callToAction" or "related" => null,
            "keywords" or "scores" or "history" or "links" or "tags" or "sections" => new JsonArray(),
            "extra" => new JsonObject(),
            "tagline" => JsonValue.Create(""),
            "readingMinutes" or "views" => JsonValue.Create(0),
            "featured" => JsonValue.Create(false),
            "price" => JsonValue.Create("0"),
            "status" => JsonValue.Create("draft"),
            "seo" => new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
            _ => null,
        };

        var actions = new List<Func<Task<string>>>
        {
            async () =>
            {
                var useTwo = Chance(0.5);
                TouchAssetField("blob");
                touchedFields.Add((image, "en", "oldBlob"));
                await Update(image, new JsonObject
                {
                    ["blob"] = new JsonObject
                    {
                        ["sha256"] = useTwo ? uploadedSha : dotSha,
                        ["name"] = useTwo ? "two.png" : "dot.png",
                        ["focalPoint"] = new JsonObject { ["x"] = 0.1 + random.Next(0, 4) * 0.2, ["y"] = 0.1 + random.Next(0, 4) * 0.2 },
                    },
                });
                return image;
            },
            async () =>
            {
                var id = Pick(articles);
                var fields = await ReadFields(id);
                if (Chance(0.5) && fields["sections"] is JsonArray raw)
                {
                    var sections = (JsonArray)raw.DeepClone();
                    var hero = sections.OfType<JsonObject>().FirstOrDefault(i => Inline(i) && (string?)i["type"] == "hero" && i["fields"] is JsonObject);
                    if (hero is not null)
                    {
                        hero["fields"]!["raw"] = FreshJson();
                        return await MutateList(0, sections, id, "sections");
                    }
                }
                await Update(id, new JsonObject { ["extra"] = FreshJson() });
                return id;
            },
            async () =>
            {
                var id = Pick([.. missingContent]);
                await Update(id, new JsonObject { ["content"] = new JsonObject { ["$markdown"] = "New _markdown_ text " + random.Next(0, 50) + "." } });
                return id;
            },
            async () =>
            {
                var fields = await ReadFields(artJson);
                var sections = (JsonArray)(fields["sections"] as JsonArray ?? new JsonArray()).DeepClone();
                var item = sections.OfType<JsonObject>().FirstOrDefault(i => Inline(i) && (string?)KeyOf(i) == nullKey && i["fields"] is JsonObject)
                    ?? sections.OfType<JsonObject>().FirstOrDefault(i => Inline(i) && i["fields"] is JsonObject);
                if (item is null)
                {
                    item = NewSection();
                    sections.Add(item);
                }
                if (item["fields"]!["note"] is JsonObject oldNote && oldNote.Count == 1 && oldNote["$markdown"] is not null)
                {
                    replacedMarkdown.Add(oldNote.ToJsonString());
                }
                item["fields"]!["note"] = Doc(Paragraph("Nested note " + random.Next(0, 100)));
                if (Chance(0.5)) item["fields"]!["words"] = null;
                return await MutateList(0, sections, artJson, "sections");
            },
            async () =>
            {
                var fields = await ReadFields(artJson);
                var sections = (JsonArray)(fields["sections"] as JsonArray ?? new JsonArray()).DeepClone();
                var inlineItems = sections.OfType<JsonObject>().Where(i => Inline(i) && i["fields"] is JsonObject && (string?)KeyOf(i) != nullKey).ToList();
                if (inlineItems.Count == 0)
                {
                    inlineItems = sections.OfType<JsonObject>().Where(i => Inline(i) && i["fields"] is JsonObject).ToList();
                }
                if (inlineItems.Count == 0)
                {
                    var added = NewSection();
                    sections.Add(added);
                    inlineItems.Add(added);
                }
                var chosen = inlineItems[random.Next(inlineItems.Count)];
                var chosenFields = chosen["fields"]!.AsObject();
                if ((string?)chosen["type"] == "faq" && chosenFields["items"] is JsonArray faqItems && faqItems.Count > 0 && faqItems[0] is JsonObject faqItem)
                {
                    faqItem["fields"]!["question"] = "Changed question " + random.Next(0, 50) + "?";
                }
                else if (chosenFields.ContainsKey("headline"))
                {
                    chosenFields["headline"] = "Changed " + random.Next(0, 100);
                }
                else
                {
                    chosenFields["attribution"] = "Changed " + random.Next(0, 50);
                }
                return await MutateList(0, sections, artJson, "sections");
            },
            () => MutateAnyList(0),
            () => MutateAnyList(1),
            () => MutateAnyList(2),
            () => MutateAnyList(3),
            async () =>
            {
                var candidates = new List<(string Id, string Field)>();
                for (var i = 0; i < articles.Length; i++)
                {
                    var key = i == 0 ? "art-json" : i == 1 ? "art-md" : i == 2 ? "art-file" : "art-obj";
                    var fields = CreateFields(key);
                    foreach (var name in new[] { "summary", "rating", "opensAt", "eventStart", "alias", "location", "keywords", "scores", "history", "extra", "links", "social", "callToAction", "tagline", "readingMinutes", "views", "featured", "price", "status", "related", "hero", "tags" })
                    {
                        if (fields?.ContainsKey(name) != true)
                        {
                            candidates.Add((articles[i], name));
                        }
                    }
                }
                var pick = candidates.Count == 0 ? (Id: artJson, Field: "summary") : candidates[random.Next(candidates.Count)];
                await Update(pick.Id, new JsonObject { [pick.Field] = FillValue(pick.Field) });
                return pick.Id;
            },
            async () =>
            {
                var id = Pick(articles);
                var fields = await ReadFields(id);
                var key = id == artJson ? "art-json" : id == artMd ? "art-md" : id == artFile ? "art-file" : "art-obj";
                var planFields = CreateFields(key) ?? [];
                var candidateNames = planFields.Select(p => p.Key).Where(k => k is not ("slug" or "heading" or "publishedOn" or "author" or "body" or "content" or "hero")).ToList();
                if (candidateNames.Count == 0)
                {
                    candidateNames.Add("summary");
                }
                var pick = candidateNames[random.Next(candidateNames.Count)];
                var empty = EmptyValue(pick);
                await Update(id, new JsonObject { [pick] = empty });
                return id;
            },
            async () =>
            {
                var targets = articles.Where(id => planBefore["steps"]!.AsArray().OfType<JsonObject>()
                    .Any(s => string.Equals(EntryIdOf(s, ns), id, StringComparison.OrdinalIgnoreCase) && (string?)s["locale"] == "nb"
                        && (s["fields"] as JsonObject)?["author"] is not null)).ToList();
                var id = targets.Count > 0 ? targets[random.Next(targets.Count)] : Pick(articles);
                var fields = await ReadFields(id);
                string? current = fields["author"] is JsonObject author && author["id"] is JsonValue aid && aid.TryGetValue<string>(out var idText)
                    ? idText
                    : fields["author"] is JsonValue av && av.GetValueKind() == System.Text.Json.JsonValueKind.String ? av.GetValue<string>() : null;
                var other = string.Equals(current, Id(ns, "kari"), StringComparison.OrdinalIgnoreCase) ? Id(ns, "ola") : Id(ns, "kari");
                touchedFields.Add((id, "nb", "author"));
                await Update(id, new JsonObject { ["author"] = other });
                return id;
            },
            async () =>
            {
                await Update(shared, new JsonObject { ["headline"] = "Shared changed " + random.Next(0, 100) });
                return shared;
            },
            async () =>
            {
                var id = Pick(articles);
                await Update(id, new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Edited *markdown* " + random.Next(0, 100) + " [link](https://example.org/edited)." } });
                return id;
            },
            async () =>
            {
                await Update(artJson, new JsonObject { ["hero"] = null });
                return artJson;
            },
            async () =>
            {
                var only = Id(ns, "asset:" + uploadedSha);
                var edit = new JsonObject { ["alt"] = Chance(0.75) ? "Edited image " + random.Next(0, 50) : null };
                if (Chance(0.5))
                {
                    edit["caption"] = "Caption " + random.Next(0, 50);
                }
                // The plan's $asset value or a set step about this image carries the edit.
                touchedFields.Add((artJson, "en", "hero"));
                TouchAssetField("alt");
                TouchAssetField("caption");
                await Update(only, edit);
                return only;
            },
            async () =>
            {
                var id = Pick(articles);
                var fields = await ReadFields(id);
                var body = fields["body"] is JsonObject existing ? (JsonObject)existing.DeepClone() : Doc(Paragraph("Body"));
                if (body["content"] is not JsonArray content)
                {
                    content = new JsonArray();
                    body["content"] = content;
                }
                content.Add(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["key"] = NewListKey(), ["componentType"] = "hero", ["ref"] = shared },
                });
                if (PlanField(id, "body") is JsonObject directive && directive.Count == 1 && directive["$markdown"] is not null)
                {
                    replacedMarkdown.Add(directive.ToJsonString());
                }
                await Update(id, new JsonObject { ["body"] = body });
                return id;
            },
            async () =>
            {
                var only = Id(ns, "asset:" + uploadedSha);
                touchedFields.Add((artJson, "en", "hero"));
                TouchAssetField("blob");
                await Update(only, new JsonObject { ["blob"] = new JsonObject { ["sha256"] = dotSha, ["name"] = "dot.png" } });
                return only;
            },
            async () =>
            {
                var only = Id(ns, "asset:" + uploadedSha);
                touchedFields.Add((artJson, "en", "hero"));
                TouchAssetField("blob");
                await Update(only, new JsonObject { ["blob"] = new JsonObject { ["sha256"] = uploadedSha, ["name"] = "renamed-" + random.Next(1000, 9999) + ".png" } });
                return only;
            },
            async () =>
            {
                var only = Id(ns, "asset:" + uploadedSha);
                touchedFields.Add((artJson, "en", "hero"));
                TouchAssetField("blob");
                await Update(only, new JsonObject
                {
                    ["blob"] = new JsonObject
                    {
                        ["sha256"] = uploadedSha,
                        ["name"] = "two.png",
                        ["focalPoint"] = new JsonObject { ["x"] = 0.25 + random.Next(0, 3) * 0.25, ["y"] = 0.25 + random.Next(0, 3) * 0.25 },
                    },
                });
                return only;
            },
            async () =>
            {
                await Update(rootId, new JsonObject { ["heading"] = "Front edited " + random.Next(0, 100) });
                touchedFields.Add((rootId, "en", "title"));
                return rootId;
            },
            async () =>
            {
                var fields = await ReadFields(artJson);
                var seo = fields["seo"] is JsonObject existing
                    ? (JsonObject)existing.DeepClone()
                    : new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null };
                seo["title"] = "SEO action " + random.Next(0, 50);
                await Update(artJson, new JsonObject { ["seo"] = seo });
                return artJson;
            },
            async () =>
            {
                var only = Id(ns, "asset:" + uploadedSha);
                touchedFields.Add((artJson, "en", "hero"));
                TouchAssetField("blob");
                await Update(only, new JsonObject { ["blob"] = null });
                return only;
            },
        };

        var count = random.Next(1, 4);
        var pickedActions = new List<int>();
        while (pickedActions.Count < count)
        {
            if (deck.Count == 0)
            {
                deck.AddRange(Enumerable.Range(0, ActionCount).OrderBy(_ => shuffle.Next()));
            }
            pickedActions.Add(deck[0]);
            deck.RemoveAt(0);
        }
        var entries = new List<string>();
        foreach (var index in pickedActions)
        {
            entries.Add(await actions[index]());
        }
        await PublishAsync(host, [.. entries.Distinct(StringComparer.Ordinal)], ct);
        return (touchedFields, editKeys, replacedMarkdown);
    }

    /// <summary>The component and list-item keys a value writes.</summary>
    private static void CollectKeys(JsonNode? node, HashSet<string> keys)
    {
        foreach (var found in Walk(node))
        {
            if (found is JsonObject obj && obj["key"] is JsonValue key && key.TryGetValue<string>(out var text)
                && (obj.ContainsKey("fields") || obj.ContainsKey("componentType") || obj.ContainsKey("type")))
            {
                keys.Add(text);
            }
        }
    }

    /// <summary>The component and list-item keys the plan writes; a key the host generated for a keyless plan item is not content the plan names.</summary>
    private static HashSet<string> PlanKeys(JsonNode plan)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>())
        {
            CollectKeys(step["fields"], keys);
        }
        return keys;
    }

    private static JsonNode? WithoutHostKeys(JsonNode? node, HashSet<string> keys)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var (name, value) in obj)
                {
                    if (name == "key" && value is JsonValue key && key.TryGetValue<string>(out var text)
                        && (obj.ContainsKey("fields") || obj.ContainsKey("componentType") || obj.ContainsKey("type"))
                        && !keys.Contains(text))
                    {
                        continue;
                    }
                    result[name] = WithoutHostKeys(value, keys);
                }
                return result;
            }
            case JsonArray array:
                return new JsonArray([.. array.Select(i => WithoutHostKeys(i, keys))]);
            default:
                return node?.DeepClone();
        }
    }

    private static IEnumerable<JsonNode> Walk(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                yield return obj;
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static async Task<Dictionary<string, List<(string Locale, string Fields)>>> ContentsAsync(AroniaTestHost host, JsonNode plan, string ns, HashSet<string> planKeys,
        IEnumerable<string> extraIds, CancellationToken ct)
    {
        var contents = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        var ids = plan["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null)
            .Select(step => step["id"] is JsonValue explicitId && explicitId.TryGetValue<string>(out var given)
                ? given
                : step["key"] is JsonValue key && key.TryGetValue<string>(out var createKey) ? Id(ns, createKey) : (string)step["id"]!)
            .ToList();
        foreach (var extra in extraIds)
        {
            if (!ids.Contains(extra, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(extra);
            }
        }
        foreach (var id in ids)
        {
            var full = await GetAsync(host, id, null, ct);
            var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string)l!).Where(l => l is not null).ToList() ?? [];
            var entries = new List<(string, string)>();
            foreach (var locale in locales.DefaultIfEmpty((string?)full["locale"] ?? "en"))
            {
                var read = await GetAsync(host, id, locale, ct);
                entries.Add((locale, WithoutHostKeys(read["fields"], planKeys)!.ToJsonString()));
            }
            contents[id] = entries;
        }
        return contents;
    }

    /// <summary>The assets the plan makes with an <c>$asset</c> value, from its files and hashes, in the plan's namespace.</summary>
    private static HashSet<string> AssetIdsInPlan(JsonNode plan, string ns, string dotSha, string twoSha)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>())
        {
            foreach (var node in Walk(step["fields"]).OfType<JsonObject>())
            {
                if (!node.ContainsKey("$asset"))
                {
                    continue;
                }
                string? sha = node["$asset"] switch
                {
                    JsonValue value when value.TryGetValue<string>(out var text) && text.StartsWith('@') => Path.GetFileName(text) switch
                    {
                        "dot.png" => dotSha,
                        "two.png" => twoSha,
                        _ => null,
                    },
                    JsonValue value when value.TryGetValue<string>(out var hash) && hash.Length == 64 => hash,
                    JsonObject blob => (string?)blob["sha256"],
                    _ => null,
                };
                if (sha is not null)
                {
                    ids.Add(Id(ns, "asset:" + sha.ToLowerInvariant()));
                }
            }
        }
        return ids;
    }

    private static string? ItemType(JsonObject item) =>
        (string?)item["type"] ?? (string?)item["componentType"] ?? (string?)(item["attrs"] as JsonObject)?["componentType"];

    private static int EqualFields(JsonObject before, JsonObject after)
    {
        if (before["fields"] is not JsonObject beforeFields || after["fields"] is not JsonObject afterFields)
        {
            return 0;
        }
        return beforeFields.Count(p => afterFields.TryGetPropertyValue(p.Key, out var now) && JsonNode.DeepEquals(p.Value, now));
    }

    private static string EntryIdOf(JsonObject step, string ns)
    {
        if (step["create"] is not null)
        {
            if (step["id"] is JsonValue id && id.TryGetValue<string>(out var explicitId))
            {
                return explicitId;
            }
            return step["key"] is JsonValue key && key.TryGetValue<string>(out var named) ? Id(ns, named) : "";
        }
        var target = step["set"];
        if (target is JsonObject obj)
        {
            if (obj["$key"] is JsonValue key && key.TryGetValue<string>(out var named))
            {
                return Id(ns, named);
            }
            if (obj["id"] is JsonValue id && id.TryGetValue<string>(out var explicitId))
            {
                return explicitId;
            }
        }
        return target is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    }

    private static string StepKey(JsonObject step, string ns) =>
        (step["create"] is not null ? "c:" : "s:") + EntryIdOf(step, ns) + ":" + ((string?)step["locale"] ?? "en");

    private static string StepLocale(JsonObject step) => (string?)step["locale"] ?? "en";

    /// <summary>Whether two steps write the same field in the same locale (an invariant field's locale is null), so applying the plan again may report them updated as they overwrite each other.</summary>
    private static bool WritersOverlap(IReadOnlyList<JsonObject> steps, string ns)
    {
        var manifest = JsonNode.Parse(RandomExportModel.Model.ManifestJson)!.AsObject();
        var types = manifest["types"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(t => (string)t["key"]!, t => t["fields"]!.AsArray().OfType<JsonObject>().ToList(), StringComparer.Ordinal);
        var typeOf = steps.Where(s => s["create"] is not null).Select(s => (Id: EntryIdOf(s, ns), Type: (string)s["create"]!))
            .ToDictionary(p => p.Id, p => p.Type, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(string Entry, string Field, string Locale)>();
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields || EntryIdOf(step, ns) is not { Length: > 0 } entry || !typeOf.TryGetValue(entry, out var typeKey)
                || !types.TryGetValue(typeKey, out var definitions))
            {
                continue;
            }
            foreach (var (name, _) in fields)
            {
                var head = name.Split('.', '[')[0];
                var field = definitions.FirstOrDefault(f => (string?)f["key"] == head)
                    ?? definitions.FirstOrDefault(f => f["renamedFrom"] is JsonArray renamed && renamed.Any(k => (string?)k == head));
                if (field is null)
                {
                    continue;
                }
                var locale = (bool?)field["localized"] == true ? StepLocale(step) : "";
                if (!seen.Add((entry, (string)field["key"]!, locale)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The last value a plan step writes to a field of an entry in a locale, or null when none does.</summary>
    private static JsonNode? ValueIn(JsonObject plan, string entryId, string locale, string field, string ns)
    {
        JsonNode? value = null;
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>())
        {
            if (string.Equals(EntryIdOf(step, ns), entryId, StringComparison.OrdinalIgnoreCase) && StepLocale(step) == locale
                && step["fields"] is JsonObject fields && fields.TryGetPropertyValue(field, out var found))
            {
                value = found;
            }
        }
        return value;
    }

    private static int CountStoredRefs(JsonNode? node, string assetId)
    {
        var count = 0;
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonValue value && value.TryGetValue<string>(out var text) && string.Equals(text, assetId, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
            else if (current is JsonObject obj)
            {
                if (obj["id"] is JsonValue id && id.TryGetValue<string>(out var idText) && string.Equals(idText, assetId, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                    continue;
                }
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
        return count;
    }

    private static string? AssetIdOfNode(JsonObject node, string ns, string dotSha, string twoSha)
    {
        var sha = node["$asset"] switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) && text.StartsWith('@') => Path.GetFileName(text) switch
            {
                "dot.png" => dotSha,
                "two.png" => twoSha,
                _ => null,
            },
            JsonValue value when value.TryGetValue<string>(out var hash) && hash.Length == 64 => hash,
            JsonObject blob => (string?)blob["sha256"],
            _ => null,
        };
        return sha is null ? null : Id(ns, "asset:" + sha.ToLowerInvariant());
    }

    private static int CountPlanAssetRefs(JsonNode? node, string assetId, string ns, string dotSha, string twoSha)
    {
        var count = 0;
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj && obj.ContainsKey("$asset"))
            {
                if (string.Equals(AssetIdOfNode(obj, ns, dotSha, twoSha), assetId, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
                continue;
            }
            if (current is JsonObject other)
            {
                foreach (var (_, child) in other)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
        return count;
    }

    private static void CheckMarkdownForms(JsonNode? before, JsonNode? after, string at, HashSet<string> excused, List<string> errors)
    {
        if (before is JsonObject beforeObj && after is JsonObject afterObj)
        {
            if (beforeObj.Count == 1 && beforeObj["$markdown"] is not null)
            {
                if (afterObj["type"] is JsonValue type && type.TryGetValue<string>(out var kind) && kind == "doc"
                    && !excused.Contains(beforeObj.ToJsonString()))
                {
                    errors.Add($"{at}: a $markdown value became a JSON document\nbefore: {beforeObj.ToJsonString()}\nafter: {afterObj.ToJsonString()}");
                }
                return;
            }
            foreach (var (name, value) in beforeObj)
            {
                if (afterObj.TryGetPropertyValue(name, out var next))
                {
                    CheckMarkdownForms(value, next, $"{at}/{name}", excused, errors);
                }
            }
            return;
        }
        if (before is JsonArray beforeArray && after is JsonArray afterArray)
        {
            var used = new bool[afterArray.Count];
            var matched = new int[beforeArray.Count];
            Array.Fill(matched, -1);
            for (var i = 0; i < beforeArray.Count; i++)
            {
                if (beforeArray[i] is JsonObject beforeItem && beforeItem["key"] is JsonValue key && key.TryGetValue<string>(out var name))
                {
                    for (var j = 0; j < afterArray.Count; j++)
                    {
                        if (!used[j] && afterArray[j] is JsonObject afterItem && afterItem["key"] is JsonValue other && other.TryGetValue<string>(out var otherName) && otherName == name)
                        {
                            matched[i] = j;
                            used[j] = true;
                            break;
                        }
                    }
                }
            }
            for (var i = 0; i < beforeArray.Count; i++)
            {
                if (matched[i] >= 0)
                {
                    continue;
                }
                for (var j = 0; j < afterArray.Count; j++)
                {
                    if (!used[j] && JsonNode.DeepEquals(beforeArray[i], afterArray[j]))
                    {
                        matched[i] = j;
                        used[j] = true;
                        break;
                    }
                }
            }
            // What is left is an item an edit changed (or one removed or added): pair the changed ones with the same type
            // and the most equal fields, so a new or removed item is never taken for a changed neighbour.
            var leftBefore = Enumerable.Range(0, beforeArray.Count).Where(i => matched[i] < 0).ToList();
            for (var i = 0; i < beforeArray.Count; i++)
            {
                if (matched[i] < 0 && beforeArray[i] is JsonObject beforeItem)
                {
                    var type = ItemType(beforeItem);
                    var best = -1;
                    var bestEqual = 0;
                    for (var j = 0; j < afterArray.Count; j++)
                    {
                        if (used[j] || afterArray[j] is not JsonObject afterItem || ItemType(afterItem) != type)
                        {
                            continue;
                        }
                        var equal = EqualFields(beforeItem, afterItem);
                        if (equal > bestEqual)
                        {
                            best = j;
                            bestEqual = equal;
                        }
                    }
                    if (best >= 0)
                    {
                        matched[i] = best;
                        used[best] = true;
                    }
                }
            }
            for (var i = 0; i < beforeArray.Count; i++)
            {
                if (matched[i] >= 0)
                {
                    CheckMarkdownForms(beforeArray[i], afterArray[matched[i]], $"{at}/{i}", excused, errors);
                }
            }
        }
    }

    [Fact]
    public async Task Random_plans_export_to_the_same_content_on_an_empty_host_and_where_they_came_from()
    {
        await using var source = await StartHostAsync();
        await using var target = await StartHostAsync();
        using var from = new CliSession(source);
        using var to = new CliSession(target);
        await from.LoginAsync();
        await to.LoginAsync();
        var seed = Seed;
        var count = Iterations;
        var deck = new List<int>();
        var shuffle = new Random(unchecked(seed * 7919 + 17));
        for (var round = 0; round < count; round++)
        {
            var roundSeed = unchecked(seed + round);
            try
            {
                await RoundAsync(roundSeed, source, target, from, to, deck, shuffle);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidOperationException(
                    $"PlanExportRandomTests failed (ARONIA_PROPERTY_SEED={seed} ARONIA_PROPERTY_ITERATIONS={round + 1} replays this round)\n{e.Message}", e);
            }
        }
    }

    private static async Task RoundAsync(int seed, AroniaTestHost source, AroniaTestHost target, CliSession from, CliSession to, List<int> deck, Random shuffle)
    {
        var random = new Random(seed);
        var ct = TestContext.Current.CancellationToken;
        var dot = Convert.FromBase64String(Png);
        var two = Convert.FromBase64String(Png2);
        var dotSha = Sha(dot);
        var twoSha = Sha(two);
        var ns = Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), "round:" + seed.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToString();
        var tag = "r" + string.Concat(unchecked((uint)seed).ToString("x8", System.Globalization.CultureInfo.InvariantCulture)
            .Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));
        var folder = Directory.CreateDirectory(Path.Combine(from.Home, "rounds", seed.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), dot, ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "two.png"), two, ct);
        foreach (var articleKey in new[] { "art-json", "art-md", "art-file", "art-obj" })
        {
            foreach (var field in new[] { "body", "content" })
            {
                var prefix = articleKey + "-" + field;
                await File.WriteAllTextAsync(Path.Combine(folder, "texts", prefix + ".md"), $"Text file {prefix} *text* with [a link](aronia:$art-md).\n", ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "texts", prefix + "-object.md"), $":::hero{{headline=\"Object file {prefix}\"}}\n:::\n", ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "texts", prefix + ".html"), $"<p>Page <strong>HTML</strong> {prefix} <a href=\"https://example.org/page\">link</a>.</p>\n", ct);
            }
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "nested.md"), "Nested *markdown* with [a link](aronia:$art-json).\n", ct);
        var plan = Path.Combine(folder, "plan.yaml");
        var planObject = Plan(random, ns, tag);
        await File.WriteAllTextAsync(plan, Aronia.Cli.Plans.YamlWriter.Write(planObject), ct);
        var refs = planObject["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null)
            .Select(s => s["id"] is JsonValue explicitId && explicitId.TryGetValue<string>(out var given)
                ? given
                : s["key"] is JsonValue key && key.TryGetValue<string>(out var createKey) ? Id(ns, createKey) : (string)s["id"]!)
            .Append(Id(ns, "asset:" + twoSha))
            .ToArray();
        string[] Export() => ["export", .. refs, "--into", plan];

        async Task<CliRun> ExportAsync()
        {
            Withhold = true;
            try
            {
                return await from.RunAsync(Export());
            }
            finally
            {
                Withhold = false;
            }
        }

        (await from.RunAsync("upload", Path.Combine(folder, "files", "dot.png"))).Ok();
        (await from.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        (await from.RunAsync("apply", plan)).Ok();
        var initial = await SnapshotAsync(folder, plan);
        (await ExportAsync()).Ok();
        await AssertSameAsync("unchanged", initial, folder, plan, ct);
        await File.WriteAllTextAsync(plan, Aronia.Cli.Plans.YamlWriter.Write(OldNestedKeys(planObject, ns)), ct);
        (await ExportAsync()).Ok();
        var normalizedText = await File.ReadAllTextAsync(plan, ct);
        var normalizedPlan = Aronia.Cli.Plans.Yaml.Parse(normalizedText, plan)!.AsObject();
        foreach (var node in Walk(normalizedPlan))
        {
            if (node is JsonObject obj)
            {
                foreach (var name in obj.Select(p => p.Key))
                {
                    Assert.False(name is "metaTitle" or "oldHeadline" or "oldRemark" or "seo.metaTitle",
                        $"round {seed}: an earlier nested key stayed in the plan: {normalizedPlan.ToJsonString()}");
                }
            }
        }
        var normalized = await SnapshotAsync(folder, plan);
        (await ExportAsync()).Ok();
        await AssertSameAsync("normalized", normalized, folder, plan, ct);
        var beforePlan = Aronia.Cli.Plans.Yaml.Parse(await File.ReadAllTextAsync(plan, ct), plan)!.AsObject();

        (await from.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        var (touched, editKeys, replacedMarkdown) = await EditAsync(source, random, shuffle, ns, twoSha, dotSha, beforePlan, deck, ct);
        (await ExportAsync()).Ok();
        var edited = await SnapshotAsync(folder, plan);
        var planJson = Aronia.Cli.Plans.Yaml.Parse(await File.ReadAllTextAsync(plan, ct), plan)!.AsObject();

        var beforeSteps = beforePlan["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var afterSteps = planJson["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.True(afterSteps.Count >= beforeSteps.Count && afterSteps.Count <= beforeSteps.Count + 1,
            $"round {seed}: step count changed {beforeSteps.Count} -> {afterSteps.Count}");
        var afterByKey = afterSteps.GroupBy(s => StepKey(s, ns)).ToDictionary(g => g.Key, g => new Queue<JsonObject>(g));
        foreach (var beforeStep in beforeSteps)
        {
            var stepKey = StepKey(beforeStep, ns);
            if (!afterByKey.TryGetValue(stepKey, out var sameKey) || sameKey.Count == 0)
            {
                // The image got a create step of its own, so the set step about it is gone or agrees with it.
                var beforeEntry = EntryIdOf(beforeStep, ns);
                if (beforeStep["set"] is not null && afterSteps.Any(s => s["create"] is not null && string.Equals(EntryIdOf(s, ns), beforeEntry, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                Assert.Fail($"round {seed}: step {stepKey} is missing");
            }
            var afterStep = sameKey.Dequeue();
            var entryId = EntryIdOf(beforeStep, ns);
            var locale = StepLocale(beforeStep);
            if (!touched.Any(t => t.Entry == entryId))
            {
                Assert.True(JsonNode.DeepEquals(beforeStep, afterStep),
                    $"round {seed}: untouched step {stepKey} changed\nbefore: {beforeStep.ToJsonString()}\nafter: {afterStep!.ToJsonString()}");
                continue;
            }
            foreach (var (name, value) in beforeStep)
            {
                if (name != "fields")
                {
                    Assert.True(afterStep!.TryGetPropertyValue(name, out var now) && JsonNode.DeepEquals(value, now), $"round {seed}: step property {name} changed on {stepKey}");
                }
            }
            var beforeFields = beforeStep["fields"] as JsonObject ?? [];
            var afterFields = afterStep!["fields"] as JsonObject ?? [];
            foreach (var (name, value) in beforeFields)
            {
                if (touched.Contains((entryId, locale, name)) || touched.Contains((entryId, locale, name.Split('.', '[')[0])))
                {
                    continue;
                }
                Assert.True(afterFields.TryGetPropertyValue(name, out var now) && JsonNode.DeepEquals(value, now),
                    $"round {seed}: untouched field {name} changed on {stepKey}\nbefore: {value?.ToJsonString()}\nafter: {now?.ToJsonString()}");
            }
            foreach (var (name, value) in afterFields)
            {
                if (touched.Contains((entryId, locale, name)) || touched.Contains((entryId, locale, name.Split('.', '[')[0])))
                {
                    continue;
                }
                Assert.True(beforeFields.TryGetPropertyValue(name, out var old) && JsonNode.DeepEquals(old, value),
                    $"round {seed}: new field {name} appeared on {stepKey}");
            }
        }
        foreach (var step in afterSteps)
        {
            if (step["fields"] is JsonObject stepFields)
            {
                Assert.False(stepFields.ContainsKey("title") && stepFields.ContainsKey("heading"),
                    $"round {seed}: old and new heading keys are both written: {step.ToJsonString()}");
                Assert.False(stepFields.ContainsKey("oldBlob") && stepFields.ContainsKey("blob"),
                    $"round {seed}: old and new blob keys are both written: {step.ToJsonString()}");
            }
        }

        var afterRoot = afterSteps.Single(s => s["create"] is not null && EntryIdOf(s, ns) == RootId);
        var afterRootFields = afterRoot["fields"] as JsonObject ?? [];
        Assert.True(afterRootFields.ContainsKey("title") && !afterRootFields.ContainsKey("heading"),
            $"round {seed}: the renamed root field became {afterRootFields.ToJsonString()}");
        Assert.Equal((string?)(await GetAsync(source, RootId, null, ct))["fields"]!["heading"], (string?)afterRootFields["title"]);

        foreach (var afterStep in afterSteps.Where(s => s["create"] is not null))
        {
            var entryId = EntryIdOf(afterStep, ns);
            var beforeStep = beforeSteps.FirstOrDefault(s => s["create"] is not null && EntryIdOf(s, ns) == entryId);
            if (beforeStep is null)
            {
                continue;
            }
            var beforeFields = beforeStep["fields"] as JsonObject ?? [];
            var afterFields = afterStep["fields"] as JsonObject ?? [];
            foreach (var rich in new[] { "body", "content" })
            {
                if (!beforeFields.ContainsKey(rich) && afterFields.TryGetPropertyValue(rich, out var added))
                {
                    var markdown = added is JsonObject m && m["$markdown"] is JsonValue value && value.TryGetValue<string>(out _);
                    var component = added is JsonObject doc && (string?)doc["type"] == "doc"
                        && (doc["content"] as JsonArray)?.OfType<JsonObject>().Any(n => (string?)n["type"] == "component") == true;
                    Assert.True(markdown || component, $"round {seed}: new rich text {rich} on {entryId} became {added?.ToJsonString()}");
                }
            }
            if (touched.Any(t => t.Entry == entryId && t.Field == "author"))
            {
                var authorFields = afterSteps.Where(s => EntryIdOf(s, ns) == entryId && s["fields"] is JsonObject f && f.ContainsKey("author"))
                    .Select(s => (JsonObject)s["fields"]!).ToList();
                var lastAuthor = authorFields.Count > 0 ? authorFields[^1]["author"] : null;
                Assert.True(lastAuthor is JsonObject authorRef && authorRef["$key"] is JsonValue authorKey
                    && authorKey.TryGetValue<string>(out _), $"round {seed}: changed author on {entryId} is {lastAuthor?.ToJsonString()} before {beforeStep["fields"]?["author"]?.ToJsonString()}");
            }
        }

        foreach (var step in afterSteps)
        {
            foreach (var node in Walk(step["fields"]))
            {
                if (node is JsonObject obj && obj["sys"] is JsonObject sys && sys["ref"] is { } sharedRef && sharedRef is not null)
                {
                    Assert.True(sharedRef is JsonObject reference && reference["$key"] is JsonValue sharedKey && sharedKey.TryGetValue<string>(out _),
                        $"round {seed}: shared component reference is {sharedRef.ToJsonString()}");
                }
            }
        }

        var planKeys = new HashSet<string>(PlanKeys(planJson), StringComparer.Ordinal);
        planKeys.UnionWith(PlanKeys(beforePlan));
        planKeys.UnionWith(editKeys);
        var assetIds = AssetIdsInPlan(planJson, ns, dotSha, twoSha);
        var formErrors = new List<string>();
        foreach (var (entry, locale, field) in touched)
        {
            var afterValue = ValueIn(planJson, entry, locale, field, ns);
            var sourceFields = (await GetAsync(source, entry, locale, ct))["fields"] as JsonObject;
            foreach (var assetId in assetIds)
            {
                if (afterSteps.Any(s => s["create"] is not null && string.Equals(EntryIdOf(s, ns), assetId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var stored = sourceFields is not null && sourceFields.TryGetPropertyValue(field, out var found) ? found : null;
                var inStored = CountStoredRefs(stored, assetId);
                var inPlan = CountPlanAssetRefs(afterValue, assetId, ns, dotSha, twoSha);
                Assert.True(inStored == inPlan, $"round {seed}: {entry} {locale} {field}: an $asset value became another reference ({inStored} vs {inPlan})");
            }
            var beforeValue = ValueIn(beforePlan, entry, locale, field, ns);
            CheckMarkdownForms(beforeValue, afterValue, $"{entry}.{locale}.{field}", replacedMarkdown, formErrors);
        }
        Assert.True(formErrors.Count == 0, $"round {seed}: {string.Join("; ", formErrors)}");

        var expected = await ContentsAsync(source, planJson, ns, planKeys, assetIds, ct);
        (await to.RunAsync("upload", Path.Combine(folder, "files", "dot.png"))).Ok();
        (await to.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        (await to.RunAsync("apply", plan)).Ok();
        var actual = await ContentsAsync(target, planJson, ns, planKeys, assetIds, ct);
        foreach (var (id, locales) in expected)
        {
            Assert.True(actual.TryGetValue(id, out var got), $"round {seed}: target is missing {id}");
            Assert.True(locales.Count == got!.Count && locales.Select(e => e.Locale).SequenceEqual(got.Select(g => g.Locale)),
                $"round {seed}: {id} locales differ: {string.Join(',', locales.Select(l => l.Locale))} vs {string.Join(',', got.Select(g => g.Locale))}");
            for (var i = 0; i < locales.Count; i++)
            {
                Assert.True(locales[i].Fields == got[i].Fields,
                    $"round {seed}: {id} ({locales[i].Locale}) differs\nsource: {locales[i].Fields}\ntarget: {got[i].Fields}");
            }
        }
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));

        // Two set steps for one locale and field, or a set step after an $asset value about the same image, write the same
        // content twice, so applying them again reports them updated even though what the entry holds is unchanged; the
        // content is the check then.
        var duplicateSets = WritersOverlap(afterSteps, ns)
            || afterSteps.Where(s => s["set"] is not null)
                .GroupBy(s => (EntryIdOf(s, ns), StepLocale(s))).Any(g => g.Count() > 1)
            || afterSteps.Any(s => s["set"] is not null && assetIds.Contains(EntryIdOf(s, ns)));
        var again = (await from.RunAsync("apply", plan)).Ok();
        if (!duplicateSets)
        {
            Assert.All(again.Data!["steps"]!.AsArray(), step => Assert.True((string?)step!["outcome"] == "unchanged", $"round {seed}: {step.ToJsonString()}"));
            Assert.Null((string?)again.Data["changeset"]);
        }
        else
        {
            var after = await ContentsAsync(source, planJson, ns, planKeys, assetIds, ct);
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
            foreach (var (id, locales) in expected)
            {
                Assert.True(locales.Select(e => e.Fields).SequenceEqual(after[id].Select(a => a.Fields)),
                    $"round {seed}: re-applying changed {id}");
            }
        }
        (await ExportAsync()).Ok();
        await AssertSameAsync("after the edit", edited, folder, plan, ct);
    }
}
