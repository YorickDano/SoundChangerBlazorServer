using Confluent.Kafka;
using Microsoft.Extensions.Options;
using SoundChangerBlazorServer.Models;
using SoundChangerBlazorServer.Models.Kafka;
using SoundChangerBlazorServer.Services.YoutubeServices;
using System.Text.Json;

namespace SoundChangerBlazorServer.Services
{
    public class KafkaConsumer : BackgroundService
    {
        private readonly string _topic;

        private readonly AudioService _audioService;
        private readonly YoutubeDownloader _youtubeDownloader;
        private IOptions<KafkaConsumerOptions> _options;

        public KafkaConsumer(IOptions<KafkaConsumerOptions> options, YoutubeDownloader youtubeDownloader,
                             AudioService audioService)
        {
            _options = options;
            _topic = options.Value.Topic;
            _audioService = audioService;
            _youtubeDownloader = youtubeDownloader;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var config = new ConsumerConfig
            {
                BootstrapServers = _options.Value.Host,
                GroupId = _options.Value.GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false,
                SecurityProtocol = SecurityProtocol.Plaintext
            };

            using var consumer = new ConsumerBuilder<Ignore, string>(config).Build();
            consumer.Subscribe(_topic);
            while (!stoppingToken.IsCancellationRequested)
            {
                var consumeResult = consumer.Consume(stoppingToken);

                var message = JsonSerializer.Deserialize<KafkaMessage>(consumeResult.Message.Value);
                var res = await _youtubeDownloader.SearchAndDownload(message.Text, YoutubeDLSharp.Options.AudioConversionFormat.Wav);
                _audioService.AddAudio(AudioFile.Init(res.Video, res.Path));
                consumer.Commit(consumeResult);
            }

            consumer.Close();
        }

        public void StopConsumer()
        {

        }
    }
}
