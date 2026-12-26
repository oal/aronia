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
/// where it came from gives the exported content. The model has every field kind; each round writes a plan with
/// directives, defaulted and missing values, nested nulls, keyless components and a JSON field, applies it, exports it,
/// edits one to three things through the API, exports it, applies it to an empty host and its own host, compares every
/// entry's content in each locale, and exports it once more. <c>ARONIA_PROPERTY_ITERATIONS</c> sets the number of rounds
/// (default 10) and <c>ARONIA_PROPERTY_SEED</c> the seed (default 806).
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

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 806;

    private static int Iterations => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var count) ? Math.Max(1, count) : 10;

    private static Task<AroniaTestHost> StartHostAsync() =>
        AroniaTestHost.StartAsync<RandomExportModel>(cms => cms.AddSite<DocsSite>().UseFileSystemBlobs(Blobs).UseNetVips());

    /// <summary>The test model with every field kind on a two-locale article, a nested rich-text field and an object field on a component.</summary>
    private sealed class RandomExportModel : IContentModel
    {
        private const string Hash = "sha256:randomexport00000000000000000000";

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
            var hero = types.Single(t => (string)t!["key"]! == "hero")!;
            var heroFields = hero["fields"]!.AsArray();
            heroFields.Add(new JsonObject
            {
                ["key"] = "attribution", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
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

    /// <summary>A seeded plan with every field kind, all value forms and the shapes that compare nulls, defaults and JSON.</summary>
    private static JsonObject Plan(Random random, string ns, string tag)
    {
        var dot = random.Next(0, 4);
        var imageBlob = new JsonObject { ["$blob"] = "@files/dot.png" };
        if (dot != 0)
        {
            imageBlob["name"] = "dot.png";
        }
        if (dot != 1)
        {
            imageBlob["focalPoint"] = new JsonObject { ["x"] = 0.25 + random.Next(0, 3) * 0.25, ["y"] = 0.25 + random.Next(0, 3) * 0.25 };
        }
        var image = new JsonObject { ["create"] = "image", ["key"] = "pic", ["fields"] = new JsonObject { ["blob"] = imageBlob } };
        if (random.Next(0, 3) != 0)
        {
            image["fields"]!["alt"] = "Dot " + random.Next(0, 3);
        }
        if (random.Next(0, 3) == 0)
        {
            image["fields"]!["caption"] = random.Next(0, 2) == 0 ? null : "A caption";
        }

        var author = new JsonObject { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = "Kari " + tag } };
        var tagOne = new JsonObject { ["create"] = "tag", ["key"] = "tag-a", ["fields"] = new JsonObject { ["label"] = "Tag A " + tag } };
        var tagTwo = new JsonObject { ["create"] = "tag", ["id"] = Id(ns, "tag-two"), ["fields"] = new JsonObject { ["label"] = "Tag Two " + tag } };

        var sections = new JsonArray(
            Component("hero", "h1", new JsonObject
            {
                ["headline"] = "Keyed " + random.Next(0, 100),
                ["attribution"] = null,
                ["raw"] = new JsonObject
                {
                    ["x"] = 1,
                    ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/r", ["url"] = "https://example.com/r" },
                    ["nested"] = new JsonObject { ["null"] = null, ["empty"] = new JsonArray(), ["obj"] = new JsonObject() },
                },
                ["meta"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
            }),
            Component("hero", null, new JsonObject
            {
                ["headline"] = "Keyless " + random.Next(0, 100),
                ["attribution"] = null,
            }),
            Component("faq", null, new JsonObject
            {
                ["items"] = new JsonArray(Component("faqItem", null, new JsonObject
                {
                    ["question"] = "Why?",
                    ["answer"] = Doc(Paragraph("Because.")),
                })),
            }));
        var articleJsonBody = Doc(
            Paragraph("Body " + random.Next(0, 100)),
            new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject
                {
                    ["key"] = "hb",
                    ["componentType"] = "hero",
                    ["fields"] = new JsonObject
                    {
                        ["headline"] = "In text " + random.Next(0, 100),
                        ["attribution"] = null,
                        ["meta"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
                    },
                },
            });
        var extraJson = new JsonObject
        {
            ["a"] = 1,
            ["b"] = random.Next(0, 2) == 0 ? null : "b",
            ["nested"] = new JsonObject
            {
                ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a", ["url"] = "https://example.com/a" },
                ["empty"] = new JsonArray(),
                ["zero"] = random.Next(0, 2) == 0 ? 0 : 1,
            },
            ["list"] = new JsonArray(1, null, "x"),
        };

        JsonObject ScalarFields(Random rng, bool includeNullable)
        {
            var fields = new JsonObject
            {
                ["status"] = rng.Next(0, 2) == 0 ? "live" : "published",
                ["readingMinutes"] = rng.Next(0, 2) == 0 ? 5 : 0,
                ["views"] = rng.Next(0, 2) == 0 ? 120 : 0,
                ["price"] = rng.Next(0, 2) == 0 ? "1.50" : "0",
            };
            if (includeNullable && rng.Next(0, 2) == 0)
            {
                fields["rating"] = rng.Next(0, 2) == 0 ? 1.50 : null;
            }
            if (includeNullable && rng.Next(0, 2) == 0)
            {
                fields["opensAt"] = rng.Next(0, 2) == 0 ? "09:30" : "10:15:30.500";
            }
            if (includeNullable && rng.Next(0, 2) == 0)
            {
                fields["eventStart"] = rng.Next(0, 2) == 0 ? "2026-01-02T03:04:05+01:00" : "2026-01-02T03:04:05Z";
            }
            if (rng.Next(0, 2) == 0)
            {
                fields["featured"] = rng.Next(0, 2) == 0;
            }
            if (rng.Next(0, 2) == 0)
            {
                fields["keywords"] = new JsonArray("one", "two");
            }
            if (rng.Next(0, 2) == 0)
            {
                fields["scores"] = new JsonArray(1, 2);
            }
            if (rng.Next(0, 2) == 0)
            {
                fields["history"] = new JsonArray("live", "draft");
            }
            if (includeNullable && rng.Next(0, 2) == 0)
            {
                fields["alias"] = rng.Next(0, 2) == 0 ? "an-alias" : null;
            }
            if (includeNullable && rng.Next(0, 2) == 0)
            {
                fields["location"] = new JsonObject { ["lat"] = 59.9, ["lng"] = 10.7 };
            }
            if (rng.Next(0, 2) == 0)
            {
                fields["tagline"] = rng.Next(0, 2) == 0 ? "Welcome" : "Hello";
            }
            return fields;
        }

        JsonObject Link(bool external) => external
            ? new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" + random.Next(0, 5) }
            : new JsonObject
            {
                ["kind"] = "internal",
                ["ref"] = new JsonObject { ["$key"] = "art-json" },
                ["anchor"] = random.Next(0, 3) == 0 ? "#team" : random.Next(0, 2) == 0 ? "" : "team",
                ["query"] = random.Next(0, 3) == 0 ? "?tab=2" : random.Next(0, 2) == 0 ? "" : "tab=2",
            };

        var artJsonFields = new JsonObject
        {
            ["slug"] = "art-json-" + tag,
            ["heading"] = "Json " + random.Next(0, 100),
            ["publishedOn"] = "2026-01-02",
            ["author"] = new JsonObject { ["$key"] = "kari" },
            ["tags"] = null,
            ["body"] = articleJsonBody,
            ["sections"] = sections,
            ["hero"] = new JsonObject { ["$asset"] = "@files/two.png", ["alt"] = "Two" },
            ["seo"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
            ["social"] = random.Next(0, 2) == 0 ? null : new JsonObject { ["title"] = random.Next(0, 2) == 0 ? null : "Social", ["noIndex"] = true, ["robots"] = null },
            ["callToAction"] = Link(random.Next(0, 2) == 0),
            ["extra"] = extraJson,
            ["feature"] = Component("hero", null, new JsonObject
            {
                ["headline"] = "Feature",
                ["attribution"] = null,
                ["meta"] = new JsonObject { ["title"] = null, ["noIndex"] = false, ["robots"] = null },
            }),
        };
        foreach (var (key, value) in ScalarFields(random, includeNullable: true))
        {
            artJsonFields[key] = value?.DeepClone();
        }
        if (random.Next(0, 2) == 0)
        {
            artJsonFields["links"] = new JsonArray(
                new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["label"] = "One", ["target"] = Link(true) } },
                new JsonObject { ["fields"] = new JsonObject { ["label"] = "Two", ["target"] = Link(false) } });
        }
        if (random.Next(0, 2) == 0)
        {
            artJsonFields["memberNote"] = "Members";
        }
        var artMdFields = new JsonObject
        {
            ["slug"] = "art-md-" + tag,
            ["heading"] = "Markdown " + random.Next(0, 100),
            ["publishedOn"] = "2026-01-03",
            ["author"] = new JsonObject { ["id"] = Id(ns, "kari") },
            ["tags"] = new JsonArray(
                new JsonObject { ["$key"] = "tag-a" },
                new JsonObject { ["id"] = Id(ns, "tag-two") }),
            ["body"] = new JsonObject { ["$markdown"] = "Hello _markdown_ " + random.Next(0, 100) + ".\n\n:::hero{headline=\"In markdown\"}\n:::\n" },
            ["sections"] = null,
            ["hero"] = Id(ns, "pic"),
            ["callToAction"] = Link(true),
            ["extra"] = random.Next(0, 2) == 0 ? null : extraJson.DeepClone(),
            ["summary"] = random.Next(0, 2) == 0 ? null : "Summary " + random.Next(0, 5),
        };
        foreach (var (key, value) in ScalarFields(random, includeNullable: true))
        {
            artMdFields[key] = value?.DeepClone();
        }
        var artFileFields = new JsonObject
        {
            ["slug"] = "art-file-" + tag,
            ["heading"] = "File " + random.Next(0, 100),
            ["publishedOn"] = "2026-01-04",
            ["author"] = new JsonObject { ["$key"] = "kari" },
            ["body"] = new JsonObject { ["$markdown"] = "@texts/body.md" },
            ["sections"] = random.Next(0, 2) == 0 ? null : new JsonArray(),
            ["hero"] = new JsonObject { ["id"] = Id(ns, "pic") },
            ["callToAction"] = Link(false),
        };
        var artObjFields = new JsonObject
        {
            ["slug"] = "art-obj-" + tag,
            ["heading"] = "Object " + random.Next(0, 100),
            ["publishedOn"] = "2026-01-05",
            ["author"] = new JsonObject { ["$key"] = "kari" },
            ["body"] = new JsonObject { ["$markdown"] = "@texts/object.md" },
            ["sections"] = new JsonArray(),
            ["seo"] = new JsonObject { ["title"] = "SEO", ["noIndex"] = false, ["robots"] = null },
        };

        JsonObject Article(string key, JsonObject fields) => new()
        {
            ["create"] = "article",
            ["key"] = key,
            ["site"] = "docs",
            ["parent"] = new JsonObject { ["$key"] = "front" },
            ["locale"] = "en",
            ["fields"] = fields,
        };

        var steps = new JsonArray(
            author,
            tagOne,
            tagTwo,
            image,
            new JsonObject
            {
                ["create"] = "landingPage",
                ["key"] = "front",
                ["id"] = RootId,
                ["site"] = "docs",
                ["fields"] = new JsonObject { ["slug"] = "front-" + tag, ["heading"] = "Front " + tag, ["publishedOn"] = "2026-01-01" },
            },
            Article("art-json", artJsonFields),
            new JsonObject
            {
                ["set"] = new JsonObject { ["$key"] = "art-json" },
                ["locale"] = "nb",
                ["fields"] = new JsonObject
                {
                    ["slug"] = "art-json-nb-" + tag,
                    ["heading"] = "Json på norsk " + random.Next(0, 100),
                    ["summary"] = random.Next(0, 2) == 0 ? null : "Sammendrag",
                    ["body"] = random.Next(0, 2) == 0
                        ? new JsonObject { ["$markdown"] = "Norsk _tekst_ " + random.Next(0, 100) + "." }
                        : Doc(Paragraph("Norsk " + random.Next(0, 100))),
                    ["extra"] = new JsonObject { ["nb"] = true, ["null"] = null },
                    ["keywords"] = new JsonArray("norsk"),
                    ["price"] = "2.50",
                },
            },
            Article("art-md", artMdFields),
            Article("art-file", artFileFields),
            Article("art-obj", artObjFields));
        return new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = ns,
            ["changeset"] = new JsonObject { ["title"] = "Random export " + random.Next(0, 10000) },
            ["publish"] = true,
            ["steps"] = steps,
        };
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

    /// <summary>Edits one to three things at random through the API and returns the entries it touched.</summary>
    private static async Task<List<string>> EditAsync(AroniaTestHost host, Random random, string ns, string uploadedSha, string dotSha, CancellationToken ct)
    {
        var artJson = Id(ns, "art-json");
        var artMd = Id(ns, "art-md");
        var artFile = Id(ns, "art-file");
        var artObj = Id(ns, "art-obj");
        var image = Id(ns, "pic");
        Task Update(string entry, JsonObject set, string? locale = null) => UpdateAsync(host, entry, set, locale, ct);
        Task Publish(string[] entries) => PublishAsync(host, entries, ct);

        var actions = new List<Func<Task<string>>>
        {
            async () =>
            {
                await Update(image, new JsonObject
                {
                    ["blob"] = new JsonObject { ["sha256"] = uploadedSha, ["name"] = "two.png", ["focalPoint"] = new JsonObject { ["x"] = 0.4, ["y"] = 0.6 } },
                });
                return image;
            },
            async () =>
            {
                await Update(image, new JsonObject
                {
                    ["blob"] = new JsonObject { ["sha256"] = dotSha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = random.Next(1, 4) * 0.2, ["y"] = random.Next(1, 4) * 0.2 } },
                });
                return image;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["sections[k:h1].note"] = Doc(Paragraph("Nested note " + random.Next(0, 100))),
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["extra"] = new JsonObject
                    {
                        ["a"] = 1,
                        ["b"] = null,
                        ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/x", ["url"] = "https://example.org/x" },
                        ["extra"] = random.Next(0, 2) == 0 ? new JsonObject { ["deep"] = new JsonArray(1, null, "") } : null,
                    },
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject { ["extra"] = new JsonObject { ["a"] = 1 } }, "nb");
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["sections[k:h1].raw"] = new JsonObject
                    {
                        ["x"] = 1,
                        ["null"] = null,
                        ["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/r", ["url"] = "https://example.org/r" },
                        ["list"] = new JsonArray(1, null),
                    },
                    ["sections[k:h1].headline"] = "Nested note " + random.Next(0, 100),
                    ["sections[k:h1].note"] = Doc(Paragraph("Nested again " + random.Next(0, 100))),
                    ["sections[k:h1].attribution"] = random.Next(0, 2) == 0 ? null : "By " + random.Next(0, 50),
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["seo.title"] = random.Next(0, 3) == 0 ? null : "Title " + random.Next(0, 50),
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["callToAction"] = random.Next(0, 2) == 0
                        ? new JsonObject { ["kind"] = "external", ["href"] = "https://example.net/" + random.Next(0, 9) }
                        : new JsonObject { ["kind"] = "internal", ["ref"] = Id(ns, "art-md"), ["anchor"] = "team", ["query"] = "tab=3" },
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["readingMinutes"] = random.Next(0, 600),
                    ["views"] = random.Next(0, 10000),
                    ["rating"] = random.Next(0, 3) == 0 ? null : 2.5,
                    ["price"] = random.Next(0, 2) == 0 ? "12.340" : "0.5",
                    ["opensAt"] = random.Next(0, 3) == 0 ? null : "15:45:10",
                    ["eventStart"] = random.Next(0, 3) == 0 ? null : "2026-02-03T04:05:06+02:00",
                    ["status"] = random.Next(0, 2) == 0 ? "published" : "draft",
                    ["featured"] = random.Next(0, 2) == 0,
                    ["keywords"] = new JsonArray("a", "b", "c"),
                    ["scores"] = new JsonArray(3, 4),
                    ["history"] = new JsonArray("published"),
                    ["alias"] = random.Next(0, 3) == 0 ? null : "the-alias",
                    ["location"] = random.Next(0, 3) == 0 ? null : new JsonObject { ["lat"] = 60.1, ["lng"] = 11.2 },
                });
                return artJson;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["tags"] = random.Next(0, 2) == 0
                        ? new JsonArray(Id(ns, "tag-a"))
                        : new JsonArray(Id(ns, "tag-two"), Id(ns, "tag-a")),
                    ["author"] = random.Next(0, 2) == 0 ? Id(ns, "kari") : new JsonObject { ["id"] = Id(ns, "kari") },
                });
                return artJson;
            },
            async () =>
            {
                // The asset the plan makes with $asset (two.png): a reference to it from another field keeps that value.
                var made = Id(ns, "asset:" + uploadedSha);
                await Update(artMd, new JsonObject
                {
                    ["hero"] = random.Next(0, 2) == 0 ? made : new JsonObject { ["id"] = made },
                });
                return artMd;
            },
            async () =>
            {
                await Update(artMd, new JsonObject
                {
                    ["body"] = new JsonObject { ["$markdown"] = "Edited _markdown_ " + random.Next(0, 100) + ".\n\n:::hero{headline=\"Edited\"}\n:::\n" },
                    ["summary"] = random.Next(0, 2) == 0 ? null : "Edited summary",
                });
                return artMd;
            },
            async () =>
            {
                await Update(artFile, new JsonObject
                {
                    ["body"] = new JsonObject { ["$markdown"] = "Text file edited " + random.Next(0, 100) + ".\n" },
                });
                return artFile;
            },
            async () =>
            {
                await Update(artObj, new JsonObject
                {
                    ["body"] = new JsonObject { ["$markdown"] = ":::hero{headline=\"Edited object file\"}\n:::\n" },
                });
                return artObj;
            },
            async () =>
            {
                await Update(artJson, new JsonObject
                {
                    ["sections"] = new JsonArray(
                        Component("hero", "h1", new JsonObject
                        {
                            ["headline"] = "Updated",
                            ["attribution"] = null,
                            ["note"] = Doc(Paragraph("Updated note.")),
                        }),
                        Component("hero", null, new JsonObject { ["headline"] = "New keyless", ["attribution"] = null }),
                        Component("faq", null, new JsonObject
                        {
                            ["items"] = new JsonArray(Component("faqItem", null, new JsonObject
                            {
                                ["question"] = "Changed?",
                                ["answer"] = Doc(Paragraph("Changed answer.")),
                            })),
                        })),
                });
                return artJson;
            },
        };
        var count = random.Next(1, 4);
        var picked = new List<int>();
        while (picked.Count < count)
        {
            var index = random.Next(0, actions.Count);
            if (!picked.Contains(index))
            {
                picked.Add(index);
            }
        }
        var touched = new List<string>();
        foreach (var index in picked)
        {
            touched.Add(await actions[index]());
        }
        await Publish([.. touched]);
        return touched;
    }

    /// <summary>The component and list-item keys the plan writes; a key the host generated for a keyless plan item is not content the plan names.</summary>
    private static HashSet<string> PlanKeys(JsonNode plan)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>())
        {
            foreach (var node in Walk(step["fields"]))
            {
                if (node is JsonObject obj && obj["key"] is JsonValue key && key.TryGetValue<string>(out var text)
                    && (obj.ContainsKey("fields") || obj.ContainsKey("componentType") || obj.ContainsKey("type")))
                {
                    keys.Add(text);
                }
            }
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

    private static async Task<Dictionary<string, List<(string Locale, string Fields)>>> ContentsAsync(AroniaTestHost host, JsonNode plan, string ns, HashSet<string> planKeys, CancellationToken ct)
    {
        var contents = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null))
        {
            var id = step["id"] is JsonValue explicitId && explicitId.TryGetValue<string>(out var given)
                ? given
                : step["key"] is JsonValue key && key.TryGetValue<string>(out var createKey) ? Id(ns, createKey) : (string)step["id"]!;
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
        for (var round = 0; round < count; round++)
        {
            var roundSeed = unchecked(seed + round);
            try
            {
                await RoundAsync(roundSeed, source, target, from, to);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidOperationException(
                    $"PlanExportRandomTests failed (ARONIA_PROPERTY_SEED={roundSeed} ARONIA_PROPERTY_ITERATIONS=1 replays this round)\n{e.Message}", e);
            }
        }
    }

    private static async Task RoundAsync(int seed, AroniaTestHost source, AroniaTestHost target, CliSession from, CliSession to)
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
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Text file body _text_.\n", ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "object.md"), ":::hero{headline=\"Object file\"}\n:::\n", ct);
        var plan = Path.Combine(folder, "plan.yaml");
        var planObject = Plan(random, ns, tag);
        await File.WriteAllTextAsync(plan, Aronia.Cli.Plans.YamlWriter.Write(planObject), ct);
        var refs = planObject["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null)
            .Select(s => s["id"] is JsonValue explicitId && explicitId.TryGetValue<string>(out var given)
                ? given
                : s["key"] is JsonValue key && key.TryGetValue<string>(out var createKey) ? Id(ns, createKey) : (string)s["id"]!).ToArray();
        string[] Export() => ["export", .. refs, "--into", plan];

        (await from.RunAsync("apply", plan)).Ok();
        var initial = await SnapshotAsync(folder, plan);
        (await from.RunAsync(Export())).Ok();
        await AssertSameAsync("unchanged", initial, folder, plan, ct);

        (await from.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        await EditAsync(source, random, ns, twoSha, dotSha, ct);
        (await from.RunAsync(Export())).Ok();
        var edited = await SnapshotAsync(folder, plan);
        var planJson = Aronia.Cli.Plans.Yaml.Parse(await File.ReadAllTextAsync(plan, ct), plan)!.AsObject();
        var planKeys = PlanKeys(planJson);
        var expected = await ContentsAsync(source, planJson, ns, planKeys, ct);

        (await to.RunAsync("apply", plan)).Ok();
        var actual = await ContentsAsync(target, planJson, ns, planKeys, ct);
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

        var again = (await from.RunAsync("apply", plan)).Ok();
        Assert.All(again.Data!["steps"]!.AsArray(), step => Assert.True((string?)step!["outcome"] == "unchanged", $"round {seed}: {step.ToJsonString()}"));
        Assert.Null((string?)again.Data["changeset"]);
        (await from.RunAsync(Export())).Ok();
        await AssertSameAsync("after the edit", edited, folder, plan, ct);
    }
}
