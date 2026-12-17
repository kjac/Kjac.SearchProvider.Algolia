using Algolia.Search.Clients;
using Kjac.SearchProvider.Algolia.Constants;
using Kjac.SearchProvider.Algolia.Services;
using Umbraco.Cms.Core.Extensions;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Search.Indexing;
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
using Umbraco.Cms.Core.Search.Querying.Sorting;

namespace Kjac.SearchProvider.Algolia.Tests;

//[Ignore("These tests might be expensive to run. Also might be volatile due to timing issues. Use with caution.")]
public class AlgoliaIndexerTests : AlgoliaTestBase
{
    protected override string IndexAlias => nameof(AlgoliaIndexerTests);

    [Test]
    public async Task CanCreateAndResetIndex()
    {
        Dictionary<string, Guid> ids = await CreateIndexStructure();

        SearchResult result = await SearchAsync(
            filters: [
                new KeywordFilter(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    [ids.First().Value.AsKeyword()],
                    false
                )
            ]
        );
        Assert.That(result.Total, Is.Not.Zero);

        SearchClient client = GetRequiredService<IAlgoliaClientFactory>().GetClient();

        var exists = await client.IndexExistsAsync(IndexAlias, CancellationToken.None);
        Assert.That(exists, Is.True);

        await Indexer.ResetAsync(IndexAlias, TestContext.CurrentContext.CancellationToken);

        WaitForIndexOperationsToComplete();

        exists = await client.IndexExistsAsync(IndexAlias, CancellationToken.None);
        Assert.That(exists, Is.True);

        result = await SearchAsync(
            filters: [
                new KeywordFilter(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    [ids.First().Value.AsKeyword()],
                    false
                )
            ]
        );
        Assert.That(result.Total, Is.Zero);
    }

    [Test]
    public async Task CanDeleteRootDocuments()
    {
        Dictionary<string, Guid> ids = await CreateIndexStructure();

        await Indexer.DeleteAsync(IndexAlias, [ids["0:root"], ids["2:root"]], TestContext.CurrentContext.CancellationToken);

        WaitForIndexOperationsToComplete();

        for (var i = 0; i < 3; i++)
        {
            SearchResult result = await SearchAsync(
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [ids[$"{i}:root"].AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(result.Total, Is.EqualTo(i == 1 ? 3 : 0));
        }
    }

    [Test]
    public async Task CanDeleteDescendantDocuments()
    {
        Dictionary<string, Guid> ids = await CreateIndexStructure();

        await Indexer.DeleteAsync(IndexAlias, [ids["1:child"], ids["2:grandchild"]], TestContext.CurrentContext.CancellationToken);

        WaitForIndexOperationsToComplete();

        for (var i = 0; i < 3; i++)
        {
            SearchResult result = await SearchAsync(
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [ids[$"{i}:root"].AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(
                result.Total,
                Is.EqualTo(
                    i switch
                    {
                        0 => 3, // all documents should still be there
                        1 => 1, // child and grandchild should be deleted
                        2 => 2  // grandchild should be deleted
                    }
                )
            );
        }
    }

    [Test]
    public async Task CanGetIndexMetadata()
    {
        Dictionary<string, Guid> ids = await CreateIndexStructure();

        IndexMetadata metadata = await Indexer.GetMetadataAsync(IndexAlias, TestContext.CurrentContext.CancellationToken);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.DocumentCount, Is.EqualTo(ids.Count));
            Assert.That(metadata.HealthStatus, Is.EqualTo(HealthStatus.Healthy));
        });

        await Indexer.ResetAsync(IndexAlias, TestContext.CurrentContext.CancellationToken);

        WaitForIndexOperationsToComplete();

        metadata = await Indexer.GetMetadataAsync(IndexAlias, TestContext.CurrentContext.CancellationToken);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.DocumentCount, Is.Zero);
            Assert.That(metadata.HealthStatus, Is.EqualTo(HealthStatus.Empty));
        });
    }

    [Test]
    public async Task CanAddVariant()
    {
        await EnsureTestIndex();

        var id = Guid.NewGuid();
        await Indexer.AddOrUpdateAsync(
            IndexAlias,
            id,
            UmbracoObjectTypes.Unknown,
            [new Variation(Culture: "en-US", Segment: null)],
            [
                new IndexField(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    new IndexValue { Keywords = [id.AsKeyword()] },
                    Culture: null,
                    Segment: null
                )
            ],
            null,
            TestContext.CurrentContext.CancellationToken
        );

        WaitForIndexOperationsToComplete();

        SearchResult result = await SearchAsync(
            culture: "en-US",
            filters: [
                new KeywordFilter(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    [id.AsKeyword()],
                    false
                )
            ]
        );

        Assert.That(result.Total, Is.EqualTo(1));

        await Indexer.AddOrUpdateAsync(
            IndexAlias,
            id,
            UmbracoObjectTypes.Unknown,
            [
                new Variation(Culture: "en-US", Segment: null),
                new Variation(Culture: "da-DK", Segment: null)
            ],
            [
                new IndexField(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    new IndexValue { Keywords = [id.AsKeyword()] },
                    Culture: null,
                    Segment: null
                )
            ],
            null,
            TestContext.CurrentContext.CancellationToken
        );

        WaitForIndexOperationsToComplete();

        foreach (var culture in new [] { "en-US", "da-DK" })
        {
            result = await SearchAsync(
                culture: culture,
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [id.AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(result.Total, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task CanRemoveVariant()
    {
        await EnsureTestIndex();

        var id = Guid.NewGuid();
        await Indexer.AddOrUpdateAsync(
            IndexAlias,
            id,
            UmbracoObjectTypes.Unknown,
            [
                new Variation(Culture: "en-US", Segment: null),
                new Variation(Culture: "da-DK", Segment: null)
            ],
            [
                new IndexField(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    new IndexValue { Keywords = [id.AsKeyword()] },
                    Culture: null,
                    Segment: null
                )
            ],
            null,
            TestContext.CurrentContext.CancellationToken
        );

        WaitForIndexOperationsToComplete();

        foreach (var culture in new [] { "en-US", "da-DK" })
        {
            SearchResult result = await SearchAsync(
                culture: culture,
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [id.AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(result.Total, Is.EqualTo(1));
        }

        await Indexer.AddOrUpdateAsync(
            IndexAlias,
            id,
            UmbracoObjectTypes.Unknown,
            [new Variation(Culture: "en-US", Segment: null)],
            [
                new IndexField(
                    Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                    new IndexValue { Keywords = [id.AsKeyword()] },
                    Culture: null,
                    Segment: null
                )
            ],
            null,
            TestContext.CurrentContext.CancellationToken
        );

        WaitForIndexOperationsToComplete();

        foreach (var culture in new [] { "en-US", "da-DK" })
        {
            SearchResult result = await SearchAsync(
                culture: culture,
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [id.AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(result.Total, Is.EqualTo(culture == "da-DK" ? 0 : 1));
        }
    }

    private async Task<Dictionary<string, Guid>> CreateIndexStructure()
    {
        await EnsureTestIndex();

        var ids = new Dictionary<string, Guid>();
        for (var i = 0; i < 3; i++)
        {
            var rootId = Guid.NewGuid();
            var childId = Guid.NewGuid();
            var grandchildId = Guid.NewGuid();
            ids.Add($"{i}:root", rootId);
            ids.Add($"{i}:child", childId);
            ids.Add($"{i}:grandchild", grandchildId);

            await Indexer.AddOrUpdateAsync(
                IndexAlias,
                rootId,
                UmbracoObjectTypes.Unknown,
                [new Variation(Culture: null, Segment: null)],
                [
                    new IndexField(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        new IndexValue { Keywords = [rootId.AsKeyword()] },
                        Culture: null,
                        Segment: null
                    )
                ],
                null,
                TestContext.CurrentContext.CancellationToken
            );

            await Indexer.AddOrUpdateAsync(
                IndexAlias,
                childId,
                UmbracoObjectTypes.Unknown,
                [new Variation(Culture: null, Segment: null)],
                [
                    new IndexField(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        new IndexValue { Keywords = [rootId.AsKeyword(), childId.AsKeyword()] },
                        Culture: null,
                        Segment: null
                    )
                ],
                null,
                TestContext.CurrentContext.CancellationToken
            );

            await Indexer.AddOrUpdateAsync(
                IndexAlias,
                grandchildId,
                UmbracoObjectTypes.Unknown,
                [new Variation(Culture: null, Segment: null)],
                [
                    new IndexField(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        new IndexValue { Keywords = [rootId.AsKeyword(), childId.AsKeyword(), grandchildId.AsKeyword()] },
                        Culture: null,
                        Segment: null
                    )
                ],
                null,
                TestContext.CurrentContext.CancellationToken
            );
        }

        WaitForIndexOperationsToComplete();

        for (var i = 0; i < 3; i++)
        {
            SearchResult result = await SearchAsync(
                filters: [
                    new KeywordFilter(
                        Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds,
                        [ids[$"{i}:root"].AsKeyword()],
                        false
                    )
                ]
            );

            Assert.That(result.Total, Is.EqualTo(3));
        }

        return ids;
    }

    private async Task EnsureTestIndex() => await EnsureIndex([$"{IndexConstants.FieldNames.Fields}.{Umbraco.Cms.Core.Constants.Search.FieldNames.PathIds}{IndexConstants.FieldTypePostfix.Keywords}"]);

    private IAlgoliaIndexManager IndexManager => GetRequiredService<IAlgoliaIndexManager>();

    private IAlgoliaIndexer Indexer => GetRequiredService<IAlgoliaIndexer>();

    private IAlgoliaSearcher Searcher => GetRequiredService<IAlgoliaSearcher>();

    private async Task<SearchResult> SearchAsync(
        string? query = null,
        IEnumerable<Filter>? filters = null,
        IEnumerable<Facet>? facets = null,
        IEnumerable<Sorter>? sorters = null,
        string? culture = null,
        string? segment = null,
        AccessContext? accessContext = null,
        int skip = 0,
        int take = 100)
    {
        SearchResult result = await Searcher.SearchAsync(
            IndexAlias,
            query,
            filters,
            facets,
            sorters,
            culture,
            segment,
            accessContext,
            skip,
            take
        );

        Assert.That(result, Is.Not.Null);
        return result;
    }

    private void WaitForIndexOperationsToComplete()
        => Thread.Sleep(4000);
}
