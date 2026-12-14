using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace TournamentParser.Data
{
    public class TournamentMatch
    {
        [JsonProperty("r")]
        public ICollection<string> Replays { get; set; } = new List<string>();
        [JsonProperty("f")]
        public string? FirstUser { get; set; }
        [JsonProperty("s")]
        public string? SecondUser { get; set; }
        [JsonProperty("t")]
        public Thread? Thread { get; set; }
        [JsonProperty("d")]
        public bool Finished { get; set; }
        /// <summary>The date of the post, as Smogon shows it; <see cref="DateTime.MinValue"/> if none could be read.</summary>
        [JsonProperty("p")]
        public DateTime PostDate { get; set; }

        [JsonProperty("w")]
        public string? Winner { get; set; }

        /// <summary>
        /// True when no post names the winner and the finalizer took for it the player who has a later match in the
        /// same tour. That guess is wrong where both players play on, as in double elimination and team tours.
        /// Written to the JSON only when true.
        /// </summary>
        [JsonProperty("g", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool WinnerGuessed { get; set; }

        [JsonIgnore]
        public bool Irrelevant { get; set; }

        public override string ToString()
        {
            return $"{FirstUser} vs. {SecondUser ?? "???"} in {Thread}";
        }
    }
}
