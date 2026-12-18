using EasyNetQ;
using Newtonsoft.Json;
using Serilog;
using System.Text;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.Enums;
using FiveSafesTes.Core.Models.Tes;
using FiveSafesTes.Core.Models.ViewModels;
using FiveSafesTes.Core.Rabbit;
using FiveSafesTes.Core.Services;
using Submission.Api.Repositories.DbContexts;

namespace Submission.Api.Services
{
    public class ConsumeInternalMessageService : BackgroundService
    {
        private readonly IBus _bus;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly MinioSettings _minioSettings;

        public ConsumeInternalMessageService(IBus bus, IServiceScopeFactory serviceScopeFactory, MinioSettings minioSettings)
        {
            _bus = bus;
            _serviceScopeFactory = serviceScopeFactory;
            _minioSettings = minioSettings;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _bus.Advanced.Connected += (sender, args) =>
            {
                Log.Information("{Function} RabbitMQ {ConnectionType} connection up: {Host}:{Port}",
                    "ExecuteAsync", args.Type, args.Hostname, args.Port);
            };
            _bus.Advanced.Disconnected += (sender, args) =>
            {
                Log.Warning("{Function} RabbitMQ {ConnectionType} connection lost: {Host}:{Port}, reason {Reason}",
                    "ExecuteAsync", args.Type, args.Hostname, args.Port, args.Reason);
            };
            _bus.Advanced.Blocked += (sender, args) =>
            {
                Log.Warning("{Function} RabbitMQ {ConnectionType} connection blocked: {Reason}",
                    "ExecuteAsync", args.Type, args.Reason);
            };
            // Fires for a message published with mandatory: true that no queue was bound to receive.
            _bus.Advanced.MessageReturned += (sender, args) =>
            {
                Log.Error("{Function} RabbitMQ returned an unroutable message: exchange {Exchange}, routing key {RoutingKey}, reason {Reason}",
                    "ExecuteAsync", args.MessageReturnedInfo.Exchange, args.MessageReturnedInfo.RoutingKey, args.MessageReturnedInfo.ReturnReason);
            };

            try
            {
                //Consume All Queue
                var subs = await _bus.Advanced.QueueDeclareAsync(QueueConstants.ProcessSub);
                _bus.Advanced.Consume<int>(subs, Process);
                Log.Information("{Function} Subscribed to queue {Queue}", "ExecuteAsync", subs.Name);

                // EasyNetQ moves a message whose handler throws, or that it can't deserialise, to this queue.
                // Reading it here writes each one to the log; reading also removes it from the queue.
                var errors = await _bus.Advanced.QueueDeclareAsync(ErrorQueueName);
                _bus.Advanced.Consume(errors, LogErrorQueueMessage);
                Log.Information("{Function} Subscribed to queue {Queue}", "ExecuteAsync", errors.Name);

                try
                {
                    var stats = await _bus.Advanced.GetQueueStatsAsync(QueueConstants.ProcessSub, stoppingToken);
                    Log.Information("{Function} Queue {Queue} at startup: {MessageCount} message(s) waiting, {ConsumerCount} consumer(s)",
                        "ExecuteAsync", QueueConstants.ProcessSub, stats.MessagesCount, stats.ConsumersCount);
                }
                catch (Exception statsEx)
                {
                    Log.Warning(statsEx, "{Function} Couldn't read stats for queue {Queue}", "ExecuteAsync", QueueConstants.ProcessSub);
                }

                //var fetch = await _bus.Advanced.QueueDeclareAsync(QueueConstants.FetchExternalFile);
                //_bus.Advanced.Consume<byte[]>(fetch, ProcessFetchExternal);
            }
            catch (Exception e)
            {
                Log.Error(e, "{Function} ConsumeProcessForm:- Failed to subscribe", "ExecuteAsync");

            }
        }

        private const string ErrorQueueName = "EasyNetQ_Default_Error_Queue";

        private void LogErrorQueueMessage(ReadOnlyMemory<byte> body, MessageProperties properties, MessageReceivedInfo info)
        {
            var text = Encoding.UTF8.GetString(body.Span);
            Log.Error("{Function} Message from {Queue}: {ErrorMessage}", "LogErrorQueueMessage", info.Queue, text);
        }


        //Implement proper check
        private bool ValidateCreate(FiveSafesTes.Core.Models.Submission sub)
        {
            return true;
        }

        private void Process(IMessage<int> message, MessageReceivedInfo info)
        {
            Log.Information("{Function} Received submission {SubmissionId} from queue {Queue} (exchange {Exchange}, routing key {RoutingKey}, redelivered {Redelivered})",
                "Process", message.Body, info.Queue, info.Exchange, info.RoutingKey, info.Redelivered);

            try
            {
                using var scope = _serviceScopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var minioHelper = scope.ServiceProvider.GetRequiredService<IMinioHelper>();

                var sub = dbContext.Submissions.First(s => s.Id == message.Body);

                try
                {
                    var messageMQ = new MQFetchFile();
                    messageMQ.OriginalUrl = sub.DockerInputLocation;
                    messageMQ.Url = sub.SourceCrate;
                    messageMQ.BucketName = sub.Project.SubmissionBucket;

                    Uri uri = null;

                    try
                    {
                        uri = new Uri(sub.DockerInputLocation);
                    }
                    catch (Exception ex)
                    {

                    }
                    Log.Information("{Function} Crate loc {Crate}", "Process", sub.DockerInputLocation);
                    if (uri != null)
                    {
                        string fileName = Path.GetFileName(uri.LocalPath);
                        Log.Information("{Function} Full file loc {File}, Incoming URL {URL}, our minio {Minio}", "Process", fileName, uri.Scheme.ToLower() + "://" + uri.Host.ToLower() + ":" + uri.Port, _minioSettings.AdminConsole.ToLower());
                        messageMQ.Key = fileName;
                        if (uri.Scheme.ToLower() + "://" + uri.Host.ToLower() + ":" + uri.Port != _minioSettings.AdminConsole.ToLower())
                        {
                            Log.Information("{Function} Copying external", "Process");
                            minioHelper.RabbitExternalObject(messageMQ);

                            var minioEndpoint = new MinioEndpoint()
                            {
                                Url = _minioSettings.AdminConsole,
                            };

                            //Do not add http. It should already have it
                            messageMQ.Url = /*"http://" +*/ minioEndpoint.Url + "/browser/" + messageMQ.BucketName + "/" + messageMQ.Key;
                            Log.Information("{Function} New url {URL}", "Process", messageMQ.Url);
                        }
                    }

                    UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.SubmissionWaitingForCrateFormatCheck, "");
                    if (ValidateCreate(sub))
                    {
                        UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.SubmissionCrateValidated, "");
                    }
                    else
                    {
                        UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.SubmissionCrateValidationFailed, "");
                        UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.Failed, "");
                    }

                    var dbproj = sub.Project;
                    var tesTask = JsonConvert.DeserializeObject<TesTask>(sub.TesJson);

                    var trestr = tesTask.Tags.Where(x => x.Key.ToLower() == "tres").Select(x => x.Value).FirstOrDefault();
                    List<string> tres = new List<string>();
                    if (!string.IsNullOrWhiteSpace(trestr))
                    {
                        tres = trestr.Split('|').Select(x => x.ToLower()).ToList();
                    }

                    var dbtres = new List<Tre>();

                    if (tres.Count == 0)
                    {
                        dbtres = dbproj.Tres;
                    }
                    else
                    {
                        foreach (var tre in tres)
                        {
                            dbtres.Add(dbproj.Tres.First(x => x.Name.ToLower() == tre.ToLower()));
                        }
                    }
                    UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.WaitingForChildSubsToComplete, "");

                    foreach (var tre in dbtres)
                    {
                        dbContext.Add(new FiveSafesTes.Core.Models.Submission()
                        {
                            DockerInputLocation = messageMQ.Url,
                            Project = dbproj,
                            StartTime = DateTime.Now.ToUniversalTime(),
                            Status = StatusType.WaitingForAgentToTransfer,
                            LastStatusUpdate = DateTime.Now.ToUniversalTime(),
                            SubmittedBy = sub.SubmittedBy,
                            Parent = sub,
                            TesId = tesTask.Id,
                            TesJson = sub.TesJson,
                            Tre = tre,
                            TesName = tesTask.Name,
                            SourceCrate = tesTask.Executors.First().Image,
                        });
                    }

                    dbContext.SaveChanges();
                    Log.Information("{Function} Processed sub for {id}", "Process", message.Body);
                }
                catch (Exception e)
                {
                    Log.Error(e, "{Function} Failed to process submission {SubmissionId}", "Process", sub.Id);
                    UpdateSubmissionStatus.UpdateStatusNoSave(sub, StatusType.Failed, e.Message);
                    dbContext.SaveChanges();

                    throw;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "{Function} failed to process.", "Process");
                throw;
            }
        }

        //private async Task ProcessFetchExternal(IMessage<byte[]> msgBytes,   MessageReceivedInfo info )
        //{
        //    try
        //    {
        //        var message = Encoding.UTF8.GetString(msgBytes.Body);
        //        await _minioHelper.RabbitExternalObject(JsonConvert.DeserializeObject<MQFetchFile>(message));
        //    }
        //    catch (Exception e)
        //    {

        //        throw;
        //    }
        //}




        private T ConvertByteArrayToType<T>(byte[] byteArray)
        {
            return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(byteArray));
        }
    }
}
