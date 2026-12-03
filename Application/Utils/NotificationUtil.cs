using Domain.Entities.Requests.Clients;

using Microsoft.Extensions.Configuration;

namespace Application.Utils
{
    public sealed class NotificationUtil
    {
        private readonly string _webBaseUrl;

        public NotificationUtil(IConfiguration configuration)
        {
            var webBaseUrl = configuration["ServiceEndpoints:WebBaseUrl"];
            if (!Uri.TryCreate(webBaseUrl, UriKind.Absolute, out var webUri))
            {
                throw new InvalidOperationException("ServiceEndpoints:WebBaseUrl must be a valid absolute URI.");
            }

            _webBaseUrl = webUri.ToString().TrimEnd('/') + "/";
        }

        public NotificationsRequest SetCreateNotifRequest(int id, string title, string message, string url)
        {
            var notif = new NotificationsRequest(id, "Create", title, message, _webBaseUrl + url);
            return notif;
        }
        public NotificationsRequest SetUpdateNotifRequest(int id, string title, string message, string url)
        {
            var notif = new NotificationsRequest(id, "Update", title, message, _webBaseUrl + url);
            return notif;
        }
        public NotificationsRequest SetDeleteNotifRequest(int id, string title, string message)
        {
            var notif = new NotificationsRequest(id, "Delete", title, message, null);
            return notif;
        }
    }
}
