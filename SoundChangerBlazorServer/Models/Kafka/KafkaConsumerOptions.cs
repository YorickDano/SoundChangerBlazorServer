namespace SoundChangerBlazorServer.Models.Kafka
{
    public class KafkaConsumerOptions
    {
        public string Host { get; set; }
        public string Topic { get; set; }
        public string GroupId { get; set; }
    }
}
