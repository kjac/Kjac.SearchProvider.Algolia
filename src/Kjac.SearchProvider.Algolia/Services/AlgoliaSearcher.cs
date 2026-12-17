using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Algolia.Search.Clients;
using Algolia.Search.Models.Search;
using Kjac.SearchProvider.Algolia.Constants;
using Kjac.SearchProvider.Algolia.Extensions;
using Kjac.SearchProvider.Algolia.Helpers;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
using Umbraco.Cms.Core.Search.Querying.Sorting;
using Umbraco.Extensions;

namespace Kjac.SearchProvider.Algolia.Services;

internal sealed class AlgoliaSearcher : AlgoliaServiceBase, IAlgoliaSearcher
{
    private readonly IAlgoliaClientFactory _clientFactory;
    private readonly ILogger<AlgoliaSearcher> _logger;

    public AlgoliaSearcher(IAlgoliaClientFactory clientFactory, ILogger<AlgoliaSearcher> logger)
    {
        _clientFactory = clientFactory;
        _logger = logger;
    }

    // TODO: implement suggestions
    public async Task<SearchResult> SearchAsync(
        string indexAlias,
        string? query,
        IEnumerable<Filter>? filters,
        IEnumerable<Facet>? facets,
        IEnumerable<Sorter>? sorters,
        string? culture,
        string? segment,
        AccessContext? accessContext,
        int skip,
        int take,
        int maxSuggestions = 0,
        CancellationToken cancellationToken = default)
    {
        if (query is null && filters is null && facets is null && sorters is null)
        {
            return new SearchResult(0, [], []);
        }

        PaginationHelper.ConvertSkipTakeToPaging(skip, take, out var pageNumber, out var pageSize);

        // filters needs splitting into two parts; regular filters (not used for faceting) and facet filters
        Filter[] filtersAsArray = filters as Filter[] ?? filters?.ToArray() ?? [];
        Facet[] facetsAsArray = facets as Facet[] ?? facets?.ToArray() ?? [];

        var validIndexAlias = indexAlias.ValidIndexAlias();

        // sorting relies on virtual index replicas in Algolia, so we'll grab the first sorter (if applicable) and
        // append a by-convention postfix to the index alias to handle sorting
        Sorter? sorter = sorters?.FirstOrDefault();
        if (sorter is not null && sorter is not ScoreSorter)
        {
            validIndexAlias = $"{validIndexAlias}_{SortingIndexReplicaPostfix(sorter)}";
        }

        var searchQueries = new List<SearchQuery>();

        void AddSearchQuery(Facet[] effectiveFacets, Filter[] effectiveFilters, bool includeHits)
        {
            var searchParams = new SearchForHits(validIndexAlias)
            {
                // add full text search query (if any)
                Query = query
            };

            // regular (textual) filters
            var regularFilterValues = string.Join(
                " AND ",
                effectiveFilters
                    .OfTypes(typeof(TextFilter), typeof(KeywordFilter))
                    .Select(FilterValue)
            );

            // system filters
            var systemFilterValues = new StringBuilder();

            // - variance filter
            var indexCultures = culture is null
                ? new[] { IndexConstants.Variation.InvariantCulture }
                : new[] { culture.IndexCulture(), IndexConstants.Variation.InvariantCulture };
            systemFilterValues.Append(FilterValue(indexCultures.Select(indexCulture => $"{IndexConstants.FieldNames.Culture}:{indexCulture}").ToArray()));

            // - protected access filter
            if (accessContext?.Bypass is not true)
            {
                Guid[] accessKeys = accessContext is null
                    ? [Guid.Empty]
                    : new[] { Guid.Empty, accessContext.PrincipalId }.Union(accessContext.GroupIds ?? []).ToArray();
                systemFilterValues.Append($" AND {FilterValue(accessKeys.Select(key => $"{IndexConstants.FieldNames.AccessKeys}:{key}").ToArray())}");
            }

            // search filters are the combination of system filters (always there) and regular filters (if any)
            searchParams.Filters = regularFilterValues.IsNullOrWhiteSpace()
                ? systemFilterValues.ToString()
                : $"{systemFilterValues} AND {regularFilterValues}";

            // numeric (including datetime) filters
            var numericFilters = effectiveFilters
                .OfTypes(
                    typeof(IntegerExactFilter),
                    typeof(IntegerRangeFilter),
                    typeof(DecimalExactFilter),
                    typeof(DecimalRangeFilter),
                    typeof(DateTimeOffsetExactFilter),
                    typeof(DateTimeOffsetRangeFilter)
                )
                .Select(filter =>
                    {
                        var filterValues = FilterValues(filter);
                        return filterValues.Length == 1
                            ? new NumericFilters(filterValues[0])
                            : new NumericFilters(
                                filterValues.Select(filterValue => new NumericFilters(filterValue)).ToList()
                            );
                    }
                )
                .ToList();

            if (numericFilters.Count != 0)
            {
                searchParams.NumericFilters = new NumericFilters(numericFilters);
            }

            // search facets are just the names of the fields (attributes) to include in the result as facets
            searchParams.Facets = effectiveFacets.Select(FieldName).ToList();

            // pagination
            searchParams.HitsPerPage = includeHits ? pageSize : 0;
            searchParams.Page = includeHits ? Convert.ToInt32(pageNumber) : 0;

            // search result data needed in the Algolia search response
            searchParams.ResponseFields = ["hits", "facets", "facets_stats", "nbHits"];

            // fields required per search result hit to return an appropriate response for the consumer (the search abstraction)
            searchParams.AttributesToRetrieve = includeHits ? [IndexConstants.FieldNames.Key, IndexConstants.FieldNames.ObjectType] : [];

            searchQueries.Add(new SearchQuery(searchParams));
        }

        // add the "main" document search, which performs all filtering to return the relevant documents.
        // this returns incorrect facet values for active facets.
        AddSearchQuery(facetsAsArray, filtersAsArray, true);

        // add "facet" searches for all active facets, in order to retrieve correct facet values for these.
        // to NOT retrieve documents for these searches - documents should only be retrieved by the "main" search.
        var activeFilterFields = filtersAsArray.Select(filter => filter.FieldName).ToArray();
        Facet[] facetsWithActiveFiltering = facetsAsArray
            .Where(facet => activeFilterFields.Contains(facet.FieldName))
            .ToArray();
        foreach (Facet facet in facetsWithActiveFiltering)
        {
            Filter? facetFilter = filtersAsArray.FirstOrDefault(filter => filter.FieldName.InvariantEquals(facet.FieldName));
            Filter[] effectiveFilters = facetFilter is null ? filtersAsArray : filtersAsArray.Except([facetFilter]).ToArray();
            AddSearchQuery([facet], effectiveFilters, false);
        }

        SearchClient client = _clientFactory.GetClient();

        SearchResponses<SearchResultDocument>? searchResponses = await client.SearchAsync<SearchResultDocument>(
            new SearchMethodParams { Requests = searchQueries },
            cancellationToken: cancellationToken
        );

        SearchResponse<SearchResultDocument>[]? searchResults = searchResponses?
            .Results
            .Select(result => result.AsSearchResponse())
            .ToArray();

        if (searchResults is null || searchResults.Length == 0)
        {
            _logger.LogError("Unable to obtain a search response from Algolia index: {indexAlias}.", validIndexAlias);
            return new SearchResult(0, [], []);
        }

        // this is the "main" search result which contains the search result hits (if any)
        SearchResponse<SearchResultDocument> hitsResponse = searchResults.First();

        // construct the correct facet values:
        // - the active facets returned by the "facet" searches
        // - all other facets from the "main" search
        // yes, this works... but only because of the backwards iteration through the search results array :)
        var facetCounts = new Dictionary<string, Dictionary<string, int>>();
        for (var i = searchResults.Length - 1; i >= 0; i--)
        {
            SearchResponse<SearchResultDocument> searchResult = searchResults[i];
            if (searchResult.Facets is null)
            {
                continue;
            }

            foreach (KeyValuePair<string, Dictionary<string, int>> facetCount in searchResult
                         .Facets
                         // ignore facets that were picked up already in a previous iteration
                         .Where(facetCount => facetCounts.ContainsKey(facetCount.Key) is false))
            {
                facetCounts[facetCount.Key] = facetCount.Value;
            }
        }

        FacetResult[] facetResults = facetsAsArray.Select(
                facet =>
                {
                    if (facetCounts.TryGetValue(
                            FieldName(facet),
                            out Dictionary<string, int>? facetValue
                        ) is false)
                    {
                        _logger.LogWarning(
                            "Algolia did not return facet values for facet: {facetName}.",
                            facet.FieldName
                        );
                        return null;
                    }

                    FacetResult facetResult = facet switch
                    {
                        KeywordFacet keywordFacet => new FacetResult(
                            keywordFacet.FieldName,
                            facetValue.Select(kvp => new KeywordFacetValue(kvp.Key, kvp.Value))
                        ),
                        IntegerExactFacet integerExactFacet => new FacetResult(
                            integerExactFacet.FieldName,
                            facetValue.Select(kvp => new IntegerExactFacetValue(int.Parse(kvp.Key), kvp.Value))
                        ),
                        DecimalExactFacet decimalExactFacet => new FacetResult(
                            decimalExactFacet.FieldName,
                            facetValue.Select(kvp => new DecimalExactFacetValue(decimal.Parse(kvp.Key, CultureInfo.InvariantCulture), kvp.Value))
                        ),
                        DateTimeOffsetExactFacet dateTimeOffsetExactFacet => new FacetResult(
                            dateTimeOffsetExactFacet.FieldName,
                            facetValue.Select(kvp => new DateTimeOffsetExactFacetValue(DateTimeOffset.FromUnixTimeSeconds(long.Parse(kvp.Key)), kvp.Value))
                        ),
                        IntegerRangeFacet integerRangeFacet => ExtractIntegerRangeFacet(integerRangeFacet, facetValue),
                        DecimalRangeFacet decimalRangeFacet => ExtractDecimalRangeFacet(decimalRangeFacet, facetValue),
                        DateTimeOffsetRangeFacet dateTimeOffsetRangeFacet => ExtractDateTimeOffsetRangeFacet(dateTimeOffsetRangeFacet, facetValue),
                        _ => throw new ArgumentOutOfRangeException(
                            nameof(facet),
                            $"Encountered an unsupported facet type (Algolia does not support range facets): {facet.GetType().Name}"
                        )
                    };

                    return facetResult;
                }
            )
            .WhereNotNull()
            .ToArray();

        Document[] documents = hitsResponse.Hits.Select(
                hit => new Document(
                    hit.Key,
                    Enum.TryParse(hit.ObjectType, out UmbracoObjectTypes umbracoObjectType)
                        ? umbracoObjectType
                        : UmbracoObjectTypes.Unknown
                )
            )
            .ToArray();

        return new SearchResult(hitsResponse.NbHits ?? 0, documents, facetResults);

        FacetResult ExtractIntegerRangeFacet(IntegerRangeFacet rangeFacet, IDictionary<string, int> facetValue)
        {
            var applicableRanges = rangeFacet.Ranges.ToDictionary(r => r.Key);
            return new FacetResult(
                rangeFacet.FieldName,
                facetValue
                    .Select(kvp => applicableRanges.TryGetValue(kvp.Key, out IntegerRangeFacetRange? range)
                        ? new IntegerRangeFacetValue(range.Key, range.MinValue, range.MaxValue, kvp.Value)
                        : null
                    )
                    .WhereNotNull()
            );
        }

        FacetResult ExtractDecimalRangeFacet(DecimalRangeFacet rangeFacet, IDictionary<string, int> facetValue)
        {
            var applicableRanges = rangeFacet.Ranges.ToDictionary(r => r.Key);
            return new FacetResult(
                rangeFacet.FieldName,
                facetValue
                    .Select(kvp => applicableRanges.TryGetValue(kvp.Key, out DecimalRangeFacetRange? range)
                        ? new DecimalRangeFacetValue(range.Key, range.MinValue, range.MaxValue, kvp.Value)
                        : null
                    )
                    .WhereNotNull()
            );
        }

        FacetResult ExtractDateTimeOffsetRangeFacet(DateTimeOffsetRangeFacet rangeFacet, IDictionary<string, int> facetValue)
        {
            var applicableRanges = rangeFacet.Ranges.ToDictionary(r => r.Key);
            return new FacetResult(
                rangeFacet.FieldName,
                facetValue
                    .Select(kvp => applicableRanges.TryGetValue(kvp.Key, out DateTimeOffsetRangeFacetRange? range)
                        ? new DateTimeOffsetRangeFacetValue(range.Key, range.MinValue, range.MaxValue, kvp.Value)
                        : null
                    )
                    .WhereNotNull()
            );
        }
    }

    private static string FilterValue(Filter filter)
    {
        var filterValues = FilterValues(filter);
        return FilterValue(filterValues);
    }

    private static string FilterValue(string[] filterValues)
        => filterValues.Length == 1
            ? filterValues[0]
            : $"({string.Join(" OR ", filterValues)})";

    // TODO: support negated filters
    private static string[] FilterValues(Filter filter)
        => filter switch
        {
            TextFilter textFilter => textFilter.Values
                .Select(value => $"{FieldName(textFilter)}:{value.EscapedFilterValue()}").ToArray(),
            KeywordFilter keywordFilter => keywordFilter.Values
                .Select(value => $"{FieldName(keywordFilter)}:{value.EscapedFilterValue()}").ToArray(),
            IntegerExactFilter integerExactFilter => integerExactFilter.Values
                .Select(value => $"{FieldName(integerExactFilter)}={value}").ToArray(),
            IntegerRangeFilter integerRangeFilter => integerRangeFilter.Ranges
                .Select(range =>
                    {
                        // NOTE: Algolia range filters include both lower and upper boundaries; Umbraco Search expects the upper
                        // boundary to be omitted, so we'll have to do this by hand (by subtracting from the upper boundary).
                        var maxValue = (range.MaxValue ?? int.MaxValue) - 1;
                        return $"{FieldName(integerRangeFilter)}:{range.MinValue ?? int.MinValue} TO {maxValue}";
                    }
                ).ToArray(),
            DecimalExactFilter decimalExactFilter => decimalExactFilter.Values
                .Select(value => $"{FieldName(decimalExactFilter)}={DecimalFilterValue(value)}").ToArray(),
            DecimalRangeFilter decimalRangeFilter => decimalRangeFilter.Ranges
                .Select(range =>
                    {
                        // NOTE: Algolia range filters include both lower and upper boundaries; Umbraco Search expects the upper
                        // boundary to be omitted, so we'll have to do this by hand (by subtracting from the upper boundary).
                        var maxValue = (range.MaxValue ?? decimal.MaxValue) - 0.01m;
                        return $"{FieldName(decimalRangeFilter)}:{DecimalFilterValue(range.MinValue ?? decimal.MinValue)} TO {DecimalFilterValue(maxValue)}";
                    }
                ).ToArray(),
            // NOTE: Algolia expects unix timestamps for dates
            DateTimeOffsetExactFilter dateTimeOffsetExactFilter => dateTimeOffsetExactFilter.Values
                .Select(value => $"{FieldName(dateTimeOffsetExactFilter)}={value.ToUnixTimeSeconds()}").ToArray(),
            DateTimeOffsetRangeFilter dateTimeOffsetRangeFilter => dateTimeOffsetRangeFilter.Ranges
                .Select(range =>
                    {
                        // NOTE: Algolia range filters include both lower and upper boundaries; Umbraco Search expects the upper
                        // boundary to be omitted, so we'll have to do this by hand (by subtracting from the upper boundary).
                        var maxValue = (range.MaxValue ?? DateTimeOffset.MaxValue).ToUnixTimeSeconds() - 1;
                        return $"{FieldName(dateTimeOffsetRangeFilter)}:{(range.MinValue ?? DateTimeOffset.UnixEpoch).ToUnixTimeSeconds()} TO {maxValue}";
                    }
                ).ToArray(),
            _ => throw new ArgumentOutOfRangeException(
                nameof(filter),
                $"Encountered an unsupported filter type: {filter.GetType().Name}"
            )
        };

    private static string FieldName(Filter filter)
        => filter switch
        {
            DateTimeOffsetExactFilter or DateTimeOffsetRangeFilter => FieldName(
                filter.FieldName,
                IndexConstants.FieldTypePostfix.DateTimeOffsets
            ),
            DecimalExactFilter or DecimalRangeFilter => FieldName(
                filter.FieldName,
                IndexConstants.FieldTypePostfix.Decimals
            ),
            IntegerExactFilter or IntegerRangeFilter => FieldName(
                filter.FieldName,
                IndexConstants.FieldTypePostfix.Integers
            ),
            KeywordFilter => FieldName(filter.FieldName, IndexConstants.FieldTypePostfix.Keywords),
            TextFilter => FieldName(filter.FieldName, IndexConstants.FieldTypePostfix.Texts),
            _ => throw new ArgumentOutOfRangeException(
                nameof(filter),
                $"Encountered an unsupported filter type: {filter.GetType().Name}"
            )
        };

    private static string FieldName(Facet facet)
        => facet switch
        {
            KeywordFacet => FieldName(facet.FieldName, IndexConstants.FieldTypePostfix.Keywords),
            IntegerExactFacet => FieldName(
                facet.FieldName,
                IndexConstants.FieldTypePostfix.Integers
            ),
            DecimalExactFacet => FieldName(
                facet.FieldName,
                IndexConstants.FieldTypePostfix.Decimals
            ),
            DateTimeOffsetExactFacet => FieldName(
                facet.FieldName,
                IndexConstants.FieldTypePostfix.DateTimeOffsets
            ),
            IntegerRangeFacet or DecimalRangeFacet or DateTimeOffsetRangeFacet => FieldName(
                RangeIndexFieldHelper.FieldName(facet.FieldName),
                IndexConstants.FieldTypePostfix.Keywords
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(facet),
                $"Encountered an unsupported facet type: {facet.GetType().Name}"
            )
        };

    private static string SortingIndexReplicaPostfix(Sorter sorter)
    {
        var fieldTypePostfix = sorter switch
        {
            DateTimeOffsetSorter => IndexConstants.FieldTypePostfix.DateTimeOffsets,
            DecimalSorter => IndexConstants.FieldTypePostfix.Decimals,
            IntegerSorter => IndexConstants.FieldTypePostfix.Integers,
            KeywordSorter => IndexConstants.FieldTypePostfix.Keywords,
            TextSorter => IndexConstants.FieldTypePostfix.Texts,
            _ => throw new ArgumentOutOfRangeException(
                nameof(sorter),
                $"Encountered an unsupported sorter type: {sorter.GetType().Name}"
            )
        };

        return $"{sorter.FieldName}{fieldTypePostfix}_{(sorter.Direction is Direction.Ascending ? "asc" : "desc")}";
    }

    private static string DecimalFilterValue(decimal value)
        => value.ToString("F2", CultureInfo.InvariantCulture);

    private record SearchResultDocument
    {
        [JsonPropertyName(IndexConstants.FieldNames.Id)]
        public required string Id { get; init; }

        [JsonPropertyName(IndexConstants.FieldNames.Key)]
        public required Guid Key { get; init; }

        [JsonPropertyName(IndexConstants.FieldNames.ObjectType)]
        public required string ObjectType { get; init; }
    }
}
