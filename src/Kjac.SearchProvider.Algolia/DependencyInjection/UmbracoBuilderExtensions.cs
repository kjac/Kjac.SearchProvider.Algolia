using Kjac.SearchProvider.Algolia.Extensions;
using Kjac.SearchProvider.Algolia.NotificationHandlers;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Search.Configuration;
using Umbraco.Cms.Core.Search.Indexing;
using CoreConstants = Umbraco.Cms.Core.Constants;

namespace Kjac.SearchProvider.Algolia.DependencyInjection;

public static class UmbracoBuilderExtensions
{
    public static IUmbracoBuilder AddAlgoliaSearchProvider(this IUmbracoBuilder builder)
    {
        builder.Services.AddAlgolia(builder.Config);

        builder.Services.Configure<IndexOptions>(
            options =>
            {
                // register Algolia indexes for draft and published content
                options.RegisterAlgoliaContentIndex<IDraftContentChangeStrategy>(
                    CoreConstants.Search.IndexAliases.DraftContent,
                    UmbracoObjectTypes.Document
                );
                options.RegisterAlgoliaContentIndex<IPublishedContentChangeStrategy>(
                    CoreConstants.Search.IndexAliases.PublishedContent,
                    UmbracoObjectTypes.Document
                );

                // register Algolia index for media
                options.RegisterAlgoliaContentIndex<IDraftContentChangeStrategy>(
                    CoreConstants.Search.IndexAliases.DraftMedia,
                    UmbracoObjectTypes.Media
                );

                // register Algolia index for members
                options.RegisterAlgoliaContentIndex<IDraftContentChangeStrategy>(
                    CoreConstants.Search.IndexAliases.DraftMembers,
                    UmbracoObjectTypes.Member
                );
            }
        );

        // ensure all indexes exist before Umbraco has finished start-up
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureIndexesNotificationHandler>();

        return builder;
    }
}
