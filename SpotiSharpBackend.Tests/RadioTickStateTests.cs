using SpotiSharpBackend;
using SpotiSharpBackend.Radio;
using static SpotiSharpBackend.Tests.Radio;

namespace SpotiSharpBackend.Tests;

public class RadioTickStateTests
{
    private const int SongMs = 180000;
    private const int EpisodeMs = 60 * 60 * 1000;

    private static RadioHarness PlayThrough(RadioHarness harness, IRadioQueueItem item, int durationMs, int stopShortMs)
    {
        harness.Tick(Playing(item, 5000, durationMs));
        harness.Wait(TimeSpan.FromMilliseconds(durationMs - stopShortMs - 5000));
        harness.Tick(Playing(item, durationMs - stopShortMs, durationMs));
        return harness;
    }

    [Fact]
    public void Advances_a_segment_across_many_stale_ticks_between_real_samples()
    {
        // UiLoop calls RadioConductor.Tick() every 2 real seconds regardless of whether
        // PlaybackStateStore got a new sample -- real pushes/pulls are sparse (~20s apart during
        // unbroken playback, per the App Remote SDK migration notes). Re-anchoring the elapsed-time
        // baseline on every one of those replayed-stale ticks (rather than only on a fresh sample)
        // used to cap the projected-end extrapolation at ~one tick interval forever, leaving a
        // playing podcast segment stuck past its boundary indefinitely.
        var segment = Segment("ep1");
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 5000, EpisodeMs)); // t=0, real sample

        // Stop right as the 15-minute segment boundary is crossed, replaying the same stale
        // snapshot every 2 seconds in between.
        for (int i = 0; i < 448; i++)
        {
            harness.Wait(2).Tick(Playing(segment, 5000, EpisodeMs));
        }

        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    #region the reported bug

    [Fact]
    public void Plays_the_podcast_when_the_song_before_it_ends_and_the_last_poll_was_slow()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        // the last sample while playing lands 8 seconds short of the end -- further out than the
        // fixed 5s tolerance the old check used, which is what left the radio silent here forever
        PlayThrough(harness, song, SongMs, stopShortMs: 8000);

        // the song finishes and Spotify reports nothing playing at all
        harness.Wait(9).Tick(Silent);

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
        Assert.False(harness.Stopped);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(2000)]
    [InlineData(8000)]
    [InlineData(20000)]
    [InlineData(45000)]
    [InlineData(120000)]
    public void Plays_the_podcast_however_stale_the_last_sample_was(int stopShortMs)
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        PlayThrough(harness, song, SongMs, stopShortMs);
        harness.Wait(TimeSpan.FromMilliseconds(stopShortMs + 1000)).Tick(Silent);

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Single(harness.Started);
    }

    [Fact]
    public void Never_gets_stuck_on_an_item_it_cannot_judge()
    {
        // a song whose duration we never learned: the end is unknowable, so the only two acceptable
        // outcomes are moving on or stopping -- what must not happen is sitting there forever
        var harness = new RadioHarness(new[] { Song("a"), Segment("ep1") });

        harness.Tick(new PlaybackSnapshot(true, "device-1", Song("a").PlayUri, 1000, 0));

        for (int i = 0; i < 200; i++) harness.Wait(3).Tick(Silent);

        Assert.True(harness.Stopped || harness.Started.Count > 0);
    }

    #endregion

    #region finishing an item

    [Fact]
    public void Advances_when_Spotify_reports_the_finished_track_paused_on_its_last_moment()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        PlayThrough(harness, song, SongMs, stopShortMs: 10000);
        harness.Wait(10).Tick(Paused(song, SongMs, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Plays_the_songs_when_a_finished_podcast_parks_rewound_to_the_start()
    {
        var segment = Segment("ep1", positionMs: 50 * 60 * 1000);
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 50 * 60 * 1000, EpisodeMs));
        harness.Wait(TimeSpan.FromMinutes(9)).Tick(Playing(segment, EpisodeMs - 8000, EpisodeMs));

        harness.Wait(9).Tick(Paused(segment, 0, EpisodeMs));

        Assert.Equal(song.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { song.PlayUri }, harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Plays_the_podcast_when_the_finished_song_parks_rewound_to_the_start()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        PlayThrough(harness, song, SongMs, stopShortMs: 8000);
        harness.Wait(9).Tick(Paused(song, 0, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
    }

    [Fact]
    public void Starts_the_podcast_when_a_finished_run_parks_on_its_first_song()
    {
        // the failure captured on device 2026-07-25: the run plays through, then Spotify parks
        // paused at the start of the FIRST track of the exhausted uri-list. That song is a run
        // member, so run-following adopted it as active and wiped the played-through evidence,
        // leaving the radio waiting forever on a parked song instead of starting the podcast.
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        harness.Wait(180).Tick(Playing(c, 1000, SongMs));

        harness.Wait(180).Tick(Paused(a, 0, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Starts_the_podcast_after_a_run_finish_the_polls_only_partly_followed()
    {
        // slow polls missed song c entirely: the active index is still on b when the park
        // shows up, but the run ended all the same -- continue past the run, not from b
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));

        harness.Wait(360).Tick(Paused(a, 0, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
    }

    [Fact]
    public void Does_not_mistake_a_pause_dragged_back_to_the_start_for_a_finish()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song, Segment("ep1") });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(3).Tick(Paused(song, 20000, SongMs));

        harness.Wait(3).Tick(Paused(song, 0, SongMs));

        Assert.Equal(song.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Does_not_mistake_a_pause_right_after_a_normal_advance_for_a_finished_run()
    {
        // the reported bug: song a auto-advances to song b (normal, mid-run), the user pauses
        // almost immediately, and the poll catches it paused at 0. That is not the run wrapping
        // back to its start -- it must not skip straight to the podcast.
        var a = Song("a");
        var b = Song("b");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Paused(b, 0, SongMs));

        Assert.Equal(b.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Advances_at_the_end_of_a_podcast_segment_not_the_end_of_the_episode()
    {
        var segment = Segment("ep1");
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 5000, EpisodeMs));
        harness.Wait(60).Tick(Playing(segment, RadioTuning.SEGMENT_LENGTH_MS - 1000, EpisodeMs));
        Assert.Equal(segment.PlayUri, harness.ActiveUri);

        harness.Wait(2).Tick(Playing(segment, RadioTuning.SEGMENT_LENGTH_MS, EpisodeMs));
        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Advances_a_segment_from_elapsed_time_when_no_fresh_sample_ever_confirms_the_crossing()
    {
        var segment = Segment("ep1");
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 5000, EpisodeMs));

        harness.Wait(RadioTuning.SEGMENT_LENGTH_MS / 1000 + 60).Tick(Playing(segment, 5000, EpisodeMs));

        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Pausing_early_in_a_segment_does_not_trigger_a_premature_advance()
    {
        var segment = Segment("ep1");
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 5000, EpisodeMs));

        harness.Wait(RadioTuning.SEGMENT_LENGTH_MS / 1000 + 60).Tick(Paused(segment, 5000, EpisodeMs));

        Assert.Equal(segment.PlayUri, harness.ActiveUri);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Ends_a_segment_early_when_the_episode_runs_out_before_the_boundary()
    {
        // the last segment of an episode: its 15 minute boundary is past the end of the episode
        var segment = Segment("ep1", positionMs: 45 * 60 * 1000);
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        const int shortEpisodeMs = 50 * 60 * 1000;

        harness.Tick(Playing(segment, 45 * 60 * 1000, shortEpisodeMs));
        harness.Wait(300).Tick(Playing(segment, shortEpisodeMs, shortEpisodeMs));

        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void A_final_segment_plays_past_the_nominal_boundary_instead_of_cutting_off()
    {
        var segment = Segment("ep1", positionMs: 0, isFinal: true);
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        const int episodeMs = 16 * 60 * 1000;

        harness.Tick(Playing(segment, 5000, episodeMs));
        harness.Wait(60).Tick(Playing(segment, RadioTuning.SEGMENT_LENGTH_MS + 1000, episodeMs));
        Assert.Equal(segment.PlayUri, harness.ActiveUri);

        harness.Wait(60).Tick(Playing(segment, episodeMs, episodeMs));
        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Stops_when_the_last_item_in_the_queue_finishes()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song });

        PlayThrough(harness, song, SongMs, stopShortMs: 3000);
        harness.Wait(4).Tick(Silent);

        Assert.True(harness.Stopped);
        Assert.False(harness.State.IsActive);
        Assert.Empty(harness.Started);
    }

    #endregion

    #region a play command that doesn't take

    [Fact]
    public void Retries_a_play_command_that_failed_then_gives_up_on_the_item()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var next = Song("b");
        var harness = new RadioHarness(new[] { song, podcast, next }) { DefaultOutcome = PlaybackAttempt.Failed };

        PlayThrough(harness, song, SongMs, stopShortMs: 3000);
        harness.Wait(4).Tick(Silent);

        // it moved to the podcast and asked for it once; the request failed transiently
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);

        // nothing happens while the command still has time to land
        harness.Wait(5).Tick(Silent);
        Assert.Single(harness.Started);

        // past the grace window with still nothing playing, it asks again
        harness.Wait(9).Tick(Silent);
        Assert.Equal(2, harness.Started.Count);

        harness.Wait(13).Tick(Silent);
        Assert.Equal(3, harness.Started.Count);

        // three attempts spent: give up on this item rather than sit on it in silence
        harness.Wait(13).Tick(Silent);
        Assert.Equal(next.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Stops_asking_once_a_retried_command_finally_takes()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast })
        {
            Outcomes = { PlaybackAttempt.Failed, PlaybackAttempt.Success }
        };

        PlayThrough(harness, song, SongMs, stopShortMs: 3000);
        harness.Wait(4).Tick(Silent);
        harness.Wait(13).Tick(Silent);
        Assert.Equal(2, harness.Started.Count);

        // it turns up on the device, so the watchdog stands down
        harness.Wait(2).Tick(Playing(podcast, 1000, EpisodeMs));
        harness.Wait(30).Tick(Playing(podcast, 31000, EpisodeMs));

        Assert.Equal(2, harness.Started.Count);
        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Skips_an_episode_Spotify_says_is_gone()
    {
        var song = Song("a");
        var dead = Segment("removed");
        var next = Song("b");
        var harness = new RadioHarness(new[] { song, dead, next })
        {
            Outcomes = { PlaybackAttempt.Unavailable, PlaybackAttempt.Success }
        };

        PlayThrough(harness, song, SongMs, stopShortMs: 3000);
        harness.Wait(4).Tick(Silent);

        Assert.Equal(new[] { dead.PlayUri, next.PlayUri }, harness.Started);
        Assert.Equal(next.PlayUri, harness.ActiveUri);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Stops_rather_than_churning_the_whole_queue_when_everything_reports_unavailable()
    {
        // an outage misreported as "unavailable" must not burn the queue down
        var items = new List<IRadioQueueItem> { Song("a") };
        for (int i = 0; i < 40; i++) items.Add(Segment($"ep{i}"));

        var harness = new RadioHarness(items) { DefaultOutcome = PlaybackAttempt.Unavailable };

        PlayThrough(harness, (QueueItem)items[0], SongMs, stopShortMs: 3000);
        harness.Wait(4).Tick(Silent);

        Assert.True(harness.Stopped);
        Assert.Equal(RadioTuning.MAX_UNAVAILABLE_SKIPS + 1, harness.Started.Count);
    }

    [Fact]
    public void Waits_for_a_freshly_issued_command_before_deciding_it_never_started()
    {
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { podcast, Song("a") });

        harness.Wait(3).Tick(Silent);
        harness.Wait(3).Tick(Silent);

        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);

        harness.Wait(8).Tick(Silent);
        Assert.Single(harness.Started);
    }

    #endregion

    #region someone else is driving

    [Fact]
    public void Reclaims_the_device_when_Spotify_autoplays_past_the_end_of_the_queue()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        PlayThrough(harness, song, SongMs, stopShortMs: 4000);

        // our uris ran out and Spotify carried on with a recommendation of its own
        harness.Wait(5).Tick(Foreign("spotify:track:spotify-picked-this"));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
    }

    [Fact]
    public void Bows_out_when_the_user_puts_something_else_on()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song, Segment("ep1") });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(9).Tick(Foreign("spotify:track:user-picked-this"));

        Assert.True(harness.Stopped);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Waits_out_a_pause_without_advancing()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        harness.Tick(Playing(song, 20000, SongMs));

        for (int i = 0; i < 30; i++) harness.Wait(3).Tick(Paused(song, 22000, SongMs));

        Assert.Equal(song.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);

        // and picks straight back up
        harness.Wait(3).Tick(Playing(song, 23000, SongMs));
        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Does_not_mistake_a_long_pause_for_the_item_having_played_through()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(5).Tick(Paused(song, 22000, SongMs));

        // the user wandered off and the device eventually dropped off Spotify Connect. Carrying the
        // last playing sample forward across ten minutes would put it way past the end of the song.
        harness.Wait(TimeSpan.FromMinutes(10)).Tick(Silent);

        Assert.Empty(harness.Started);
        Assert.NotEqual(podcast.PlayUri, harness.ActiveUri);

        harness.Wait(31).Tick(Silent);
        Assert.True(harness.Stopped);
    }

    [Fact]
    public void Stops_after_sustained_silence_that_is_not_the_end_of_an_item()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song, Segment("ep1") });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(9).Tick(Silent);

        Assert.False(harness.Stopped);

        harness.Wait(TimeSpan.FromMilliseconds(RadioTuning.DEAD_AIR_TIMEOUT_MS + 1000)).Tick(Silent);

        Assert.True(harness.Stopped);
        Assert.Empty(harness.Started);
    }

    #endregion

    #region song runs

    [Fact]
    public void Follows_Spotify_through_a_song_run_without_issuing_new_commands()
    {
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        Assert.Equal(b.PlayUri, harness.ActiveUri);

        harness.Wait(180).Tick(Playing(c, 1000, SongMs));
        Assert.Equal(c.PlayUri, harness.ActiveUri);

        // the whole run was queued in one command up front, so nothing more was sent
        Assert.Empty(harness.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ignores_a_stale_report_of_a_later_run_song_left_over_from_flushing_the_queue(bool stalePlaying)
    {
        // captured on device 2026-11-30 06:59 (radio-bug-20261130-065946): tapping "body" flushed
        // Spotify's queue with two skip-nexts, then played body. The last push from those skips -
        // Spotify on the run's third song - was still the newest snapshot 46ms after the play, so the
        // radio "followed Spotify ahead" to it, then read body actually starting as the listener
        // taking over, and stopped.
        var body = Song("body");
        var carolina = Song("carolina");
        var crystallized = Song("crystallized");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { body, carolina, crystallized, podcast });

        harness.Tick(stalePlaying ? Playing(crystallized, 0, SongMs) : Paused(crystallized, 0, SongMs));
        Assert.Equal(body.PlayUri, harness.ActiveUri);

        harness.Wait(1).Tick(Playing(body, 500, SongMs));
        harness.Wait(6).Tick(Playing(body, 6500, SongMs));

        Assert.Equal(body.PlayUri, harness.ActiveUri);
        Assert.False(harness.Stopped);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Still_follows_Spotify_ahead_in_the_run_once_the_start_grace_runs_out()
    {
        // The guard above only lasts for the start grace window: if Spotify really is on a later
        // run song and never shows the one the radio started, follow it rather than restarting.
        var a = Song("a");
        var b = Song("b");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, podcast });

        harness.Tick(Playing(b, 1000, SongMs));
        Assert.Equal(a.PlayUri, harness.ActiveUri);

        harness.Wait(RadioTuning.START_GRACE_MS / 1000 + 1).Tick(Playing(b, 14000, SongMs));
        Assert.Equal(b.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Moves_forward_when_a_song_appears_twice_in_the_same_run()
    {
        var a = Song("a");
        var b = Song("b");
        var aAgain = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, aAgain, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        harness.Wait(180).Tick(Playing(aAgain, 1000, SongMs));

        Assert.Equal(2, harness.State.ActiveIndex);
    }

    [Fact]
    public void Treats_a_repeat_of_the_current_episode_as_the_same_segment_not_a_run()
    {
        // every segment of an episode shares one uri, so run matching must not apply to podcasts
        var first = Segment("ep1", 0);
        var second = Segment("ep1", RadioTuning.SEGMENT_LENGTH_MS);
        var harness = new RadioHarness(new[] { first, second });

        harness.Tick(Playing(first, 1000, EpisodeMs));
        Assert.Equal(0, harness.State.ActiveIndex);

        harness.Wait(60).Tick(Playing(first, RadioTuning.SEGMENT_LENGTH_MS, EpisodeMs));
        Assert.Equal(1, harness.State.ActiveIndex);
    }

    [Fact]
    public void Starts_the_podcast_when_a_leftover_queue_replays_an_earlier_song_after_the_run()
    {
        // captured on device 2026-09-24 15:04: the run played through, then Spotify reached a
        // leftover copy of its first song queued by an earlier Play. The radio followed it back
        // up the run and kept cycling instead of starting the podcast.
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        PlayThrough(harness.Wait(180), c, SongMs, stopShortMs: 1000);

        harness.Wait(3).Tick(Playing(a, 0, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
        Assert.Empty(harness.Skipped);
    }

    [Fact]
    public void Skips_an_earlier_radio_song_that_plays_out_of_turn_instead_of_moving_back()
    {
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        harness.Wait(20).Tick(Playing(b, 20000, SongMs));

        // nothing heard from Spotify for long enough that b could have finished, then a leftover
        // queued copy of a turns up
        harness.Wait(200).Tick(Playing(a, 0, SongMs));

        Assert.Equal(b.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { a.PlayUri }, harness.Skipped);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Sends_one_skip_while_it_lands_then_tries_again_if_it_never_did()
    {
        var a = Song("a");
        var b = Song("b");
        var harness = new RadioHarness(new[] { a, b, Segment("ep1") });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        harness.Wait(20).Tick(Playing(b, 20000, SongMs));

        harness.Wait(200).Tick(Playing(a, 0, SongMs));
        harness.Wait(2).Tick(Playing(a, 2000, SongMs));
        Assert.Single(harness.Skipped);

        harness.Wait(4).Tick(Playing(a, 6000, SongMs));
        Assert.Equal(2, harness.Skipped.Count);
    }

    [Fact]
    public void Stays_in_radio_mode_while_paused_on_an_earlier_radio_song()
    {
        var a = Song("a");
        var b = Song("b");
        var harness = new RadioHarness(new[] { a, b, Segment("ep1") });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        harness.Wait(20).Tick(Paused(b, 20000, SongMs));

        harness.Wait(2).Tick(Paused(a, 30000, SongMs));

        Assert.Equal(b.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Skipped);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Moves_on_when_Spotify_replays_the_song_that_just_finished()
    {
        // captured on device 2026-09-24 10:30: a leftover queued copy of the finishing song
        // started straight after it, and the radio sat through the whole song again
        var a = Song("a");
        var b = Song("b");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(180).Tick(Playing(b, 1000, SongMs));
        PlayThrough(harness.Wait(1), b, SongMs, stopShortMs: 300);

        harness.Wait(1).Tick(Playing(b, 0, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
    }

    [Fact]
    public void Catches_a_replay_when_the_last_sample_before_it_was_well_short_of_the_end()
    {
        var a = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, podcast });

        harness.Tick(Playing(a, 1000, SongMs));
        harness.Wait(TimeSpan.FromMilliseconds(SongMs - 21000)).Tick(Playing(a, SongMs - 20000, SongMs));

        // the next sample lands 23s later, already a few seconds into the replay
        harness.Wait(23).Tick(Playing(a, 3000, SongMs));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
    }

    [Fact]
    public void Follows_a_song_the_radio_really_plays_twice_in_a_row_without_restarting_it()
    {
        var a = Song("a");
        var aAgain = Song("a");
        var harness = new RadioHarness(new[] { a, aAgain, Segment("ep1") });

        PlayThrough(harness, a, SongMs, stopShortMs: 300);
        harness.Wait(1).Tick(Playing(aAgain, 0, SongMs));

        Assert.Equal(1, harness.State.ActiveIndex);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Dragging_a_song_back_to_the_start_mid_way_is_not_a_replay()
    {
        var a = Song("a");
        var harness = new RadioHarness(new[] { a, Segment("ep1") });

        harness.Tick(Playing(a, 60000, SongMs));
        harness.Wait(2).Tick(Playing(a, 0, SongMs));

        Assert.Equal(a.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Bows_out_when_the_listener_jumps_to_a_later_radio_item_mid_song()
    {
        var a = Song("a");
        var podcast = Segment("ep1");
        var later = Song("z");
        var harness = new RadioHarness(new[] { a, podcast, later });

        harness.Tick(Playing(a, 20000, SongMs));
        harness.Wait(2).Tick(Playing(later, 0, SongMs));
        Assert.False(harness.Stopped);

        harness.Wait(4).Tick(Playing(later, 4000, SongMs));

        Assert.True(harness.Stopped);
        Assert.Empty(harness.Skipped);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Lets_the_listener_switch_to_an_album_that_shares_songs_with_the_radio()
    {
        // radio-bug-20261103-154326.txt, 11-02 16:59: Reece put on a brakence album part way
        // through "Great Kid". Most of the album is in the radio too, so the radio skipped eight
        // album songs in eight seconds and only bowed out at the first one it didn't have.
        var greatKid = Song("great-kid");
        var madeleine = Song("madeleine");
        var sinkfly = Song("sinkfly");
        var crystallized = Song("crystallized");
        var harness = new RadioHarness(new[] { greatKid, Segment("ep1"), madeleine, sinkfly, crystallized });

        harness.Tick(Playing(greatKid, 164409, 250800));
        harness.Wait(2).Tick(Playing(greatKid, 166852, 250800));

        harness.Wait(TimeSpan.FromMilliseconds(100)).Tick(Playing(madeleine, 0, 238906));
        harness.Wait(1).Tick(Playing(madeleine, 815, 238906));
        harness.Wait(3).Tick(Playing(madeleine, 4228, 238906));

        Assert.Empty(harness.Skipped);
        Assert.True(harness.Stopped);
        Assert.Contains("listener took over", harness.State.LastReason);
    }

    [Fact]
    public void Lets_the_listener_switch_while_the_radio_is_paused()
    {
        // 11-02 12:07: paused part way through a podcast segment for six minutes, then started an
        // album; the radio skipped three of its songs before giving up
        var segment = Segment("ep1", positionMs: 8100000);
        var album = Song("with-or-without-it");
        var harness = new RadioHarness(new IRadioQueueItem[] { segment, Song("a"), album });

        harness.Tick(Playing(segment, 8660000, 9539313));
        harness.Wait(5).Tick(Paused(segment, 8665916, 9539313));

        harness.Wait(382).Tick(Playing(album, 0, SongMs));
        harness.Wait(4).Tick(Playing(album, 4000, SongMs));

        Assert.Empty(harness.Skipped);
        Assert.True(harness.Stopped);
    }

    [Fact]
    public void One_stale_report_of_another_radio_song_does_not_end_the_radio()
    {
        var a = Song("a");
        var b = Song("b");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, podcast, b });

        harness.Tick(Playing(a, 20000, SongMs));
        harness.Wait(2).Tick(Playing(b, 90000, SongMs));
        harness.Wait(2).Tick(Playing(a, 24000, SongMs));
        harness.Wait(10).Tick(Playing(a, 34000, SongMs));

        Assert.False(harness.Stopped);
        Assert.Empty(harness.Skipped);
        Assert.Equal(a.PlayUri, harness.ActiveUri);
    }

    #endregion

    #region editing the queue while it plays

    [Fact]
    public void Resyncing_an_edited_queue_does_not_restart_what_is_playing()
    {
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        harness.Tick(Playing(a, 20000, SongMs));
        harness.State.Resync(new[] { a, c, podcast }, 0);

        Assert.Equal(a.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);

        harness.Wait(30).Tick(Playing(a, 50000, SongMs));
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Keeps_going_when_the_device_plays_a_song_that_was_removed_from_the_queue()
    {
        var a = Song("a");
        var b = Song("b");
        var c = Song("c");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, b, c, podcast });

        PlayThrough(harness, a, SongMs, stopShortMs: 4000);

        // b is removed from the list, but Spotify was handed the whole run up front and still has it
        harness.State.Resync(new[] { a, c, podcast }, 0);
        harness.Wait(5).Tick(Foreign(b.PlayUri));

        Assert.Equal(c.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { c.PlayUri }, harness.Started);
        Assert.False(harness.Stopped);
    }

    #endregion

    #region skipping by hand

    [Fact]
    public void Skipping_by_hand_starts_the_next_item()
    {
        var a = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { a, podcast });

        harness.Tick(Playing(a, 20000, SongMs)).Skip();

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Equal(new[] { podcast.PlayUri }, harness.Started);
    }

    [Fact]
    public void Skipping_past_the_last_item_stops_the_radio()
    {
        var harness = new RadioHarness(new[] { Song("a") });

        harness.Tick(Playing(Song("a"), 20000, SongMs)).Skip();

        Assert.True(harness.Stopped);
        Assert.False(harness.State.IsActive);
    }

    [Fact]
    public void Does_nothing_once_stopped()
    {
        var harness = new RadioHarness(new[] { Song("a"), Segment("ep1") });
        harness.State.Stop();

        harness.Wait(60).Tick(Silent).Tick(Playing(Song("a"), 1000, SongMs)).Skip();

        Assert.Empty(harness.Started);
        Assert.False(harness.State.IsActive);
    }

    #endregion

    #region a long session

    [Fact]
    public void Plays_a_full_queue_across_every_way_spotify_reports_an_ending()
    {
        // Every ending shape observed on real devices, cycled across a whole session:
        //  - the finished item drops off entirely (silent)
        //  - Spotify parks paused at the start of the finished context (run's first song)
        //  - Spotify reports the finished item paused on its last moment
        //  - Spotify autoplays a recommendation of its own past the end
        // Whatever the shape, every item in the queue must still be reached in order.
        var queue = new List<IRadioQueueItem>();
        for (int block = 0; block < 8; block++)
        {
            queue.Add(Song($"s{block}a"));
            queue.Add(Song($"s{block}b"));
            queue.Add(Song($"s{block}c"));
            queue.Add(Segment($"ep{block}"));
        }

        var harness = new RadioHarness(queue);
        int endingStyle = 0;

        for (int i = 0; i < queue.Count; i++)
        {
            var item = queue[i];
            int durationMs = item.IsPodcastSegment ? EpisodeMs : SongMs;
            int endMs = item.IsPodcastSegment ? RadioTuning.SEGMENT_LENGTH_MS : durationMs;

            for (int progress = 1000; progress < endMs; progress += 3000)
            {
                harness.Tick(Playing(item, progress, durationMs)).Wait(3);
            }
            Assert.Equal(item.PlayUri, harness.ActiveUri);

            if (item.IsPodcastSegment)
            {
                // a mid-episode boundary: the episode keeps playing straight past it
                harness.Tick(Playing(item, endMs + 500, durationMs));
            }
            else if (i + 1 < queue.Count && !queue[i + 1].IsPodcastSegment)
            {
                // mid-run: Spotify moves on to the next song by itself; the next iteration's
                // first playing tick is the transition
                continue;
            }
            else
            {
                harness.Wait(3);
                switch (endingStyle++ % 4)
                {
                    case 0:
                        harness.Tick(Silent);
                        break;
                    case 1:
                        int runStart = i;
                        while (runStart > 0 && !queue[runStart - 1].IsPodcastSegment) runStart--;
                        harness.Tick(Paused(queue[runStart], 0, durationMs));
                        break;
                    case 2:
                        harness.Tick(Paused(item, endMs, durationMs));
                        break;
                    case 3:
                        harness.Tick(Foreign($"spotify:track:autoplay{i}"));
                        break;
                }
            }

            if (i + 1 < queue.Count)
            {
                Assert.Equal(queue[i + 1].PlayUri, harness.ActiveUri);
            }
            else
            {
                Assert.True(harness.Stopped);
            }
        }

        // one issued command per boundary between conducted units, none within runs
        Assert.Equal(15, harness.Started.Count);
    }

    [Fact]
    public void Plays_a_full_queue_end_to_end_under_a_poll_that_keeps_getting_slower()
    {
        // the reported shape of the bug: the longer it runs, the worse the sampling gets. Every item
        // must still be reached.
        var queue = new List<IRadioQueueItem>();
        for (int block = 0; block < 8; block++)
        {
            queue.Add(Song($"s{block}a"));
            queue.Add(Song($"s{block}b"));
            queue.Add(Song($"s{block}c"));
            queue.Add(Segment($"ep{block}"));
        }

        var harness = new RadioHarness(queue);
        var reached = new List<string> { harness.ActiveUri! };

        int pollSeconds = 2;

        for (int i = 0; i < queue.Count; i++)
        {
            var item = queue[i];
            int durationMs = item.IsPodcastSegment ? EpisodeMs : SongMs;
            int endMs = item.IsPodcastSegment
                ? item.PositionMs + RadioTuning.SEGMENT_LENGTH_MS
                : durationMs;

            // poll through the item at the current cadence
            for (int progress = 1000; progress < endMs; progress += pollSeconds * 1000)
            {
                harness.Tick(Playing(item, progress, durationMs)).Wait(pollSeconds);
            }

            // it finishes; Spotify reports nothing playing until the next command lands
            harness.Wait(pollSeconds).Tick(Silent);

            // the loop degrades as the session goes on, well past anything a fixed tolerance could
            // have been picked to cover
            pollSeconds = Math.Min(pollSeconds * 2, 120);

            if (harness.State.IsActive) reached.Add(harness.ActiveUri!);
        }

        Assert.Equal(queue.Select(item => item.PlayUri), reached);
        Assert.True(harness.Stopped);
    }

    #endregion

    #region long pauses and gaps in observation

    [Fact]
    public void Keeps_the_queue_when_playback_resumes_hours_after_a_pause()
    {
        var segment = Segment("ep1");
        var harness = new RadioHarness(new[] { segment, Song("a") });

        harness.Tick(Playing(segment, 60000, EpisodeMs));
        harness.Tick(Paused(segment, 60000, EpisodeMs));

        harness.Wait(TimeSpan.FromHours(3));
        harness.Tick(Playing(segment, 60000, EpisodeMs));

        Assert.Equal(segment.PlayUri, harness.ActiveUri);
        Assert.False(harness.Stopped);
    }

    [Fact]
    public void Does_not_skip_ahead_when_observation_resumes_after_a_long_gap()
    {
        // The conductor holds while no usable snapshot is arriving, but wall-clock time keeps
        // running. Without being told about the gap the first tick afterwards projects hours of
        // "playback" and jumps the queue, even though the listener only paused.
        var segment = Segment("ep1");
        var harness = new RadioHarness(new[] { segment, Song("a") });

        harness.Tick(Playing(segment, 60000, EpisodeMs));

        harness.Wait(TimeSpan.FromHours(2));
        harness.State.NotifyObservationGap(harness.Now);
        harness.Tick(Playing(segment, 62000, EpisodeMs));

        Assert.Equal(segment.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
    }

    [Fact]
    public void Bows_out_when_something_else_plays_after_a_long_gap()
    {
        // Elapsed wall clock is not evidence our segment played through. Crediting it would
        // make the radio grab playback back instead of letting the listener's choice stand.
        var segment = Segment("ep1");
        var harness = new RadioHarness(new[] { segment, Song("a") });

        harness.Tick(Playing(segment, 60000, EpisodeMs));

        harness.Wait(TimeSpan.FromHours(2));
        harness.Tick(Foreign("spotify:track:user-picked-this"));

        Assert.True(harness.Stopped);
        Assert.Empty(harness.Started);
    }


    [Fact]
    public void Holds_its_place_through_a_five_minute_call_and_carries_on_from_the_widget()
    {
        // Paused for a phone call mid-segment, resumed from Spotify's own widget. The queue
        // position must survive, the five idle minutes must not count as listening, and the
        // segment must still end at its real boundary rather than immediately.
        var segment = Segment("ep1");
        var song = Song("a");
        var harness = new RadioHarness(new[] { segment, song });

        harness.Tick(Playing(segment, 60000, EpisodeMs));

        // the call: Spotify pauses, and the 2s UiLoop keeps ticking the paused snapshot
        for (int i = 0; i < 150; i++) harness.Wait(2).Tick(Paused(segment, 60000, EpisodeMs));

        Assert.Equal(segment.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);
        Assert.False(harness.Stopped);

        // play on the widget: same item, same position
        harness.Tick(Playing(segment, 60000, EpisodeMs));
        Assert.Equal(segment.PlayUri, harness.ActiveUri);
        Assert.Empty(harness.Started);

        // and the segment still runs to its real end before the song is queued
        harness.Wait(TimeSpan.FromMinutes(10)).Tick(Playing(segment, 660000, EpisodeMs));
        Assert.Equal(segment.PlayUri, harness.ActiveUri);

        harness.Wait(TimeSpan.FromMinutes(5)).Tick(Playing(segment, 960000, EpisodeMs));
        Assert.Equal(song.PlayUri, harness.ActiveUri);
    }

    #endregion

    #region decision reasons for the diagnostics log

    [Fact]
    public void Names_the_foreign_song_when_bowing_out()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song, Segment("ep1") });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(9).Tick(Foreign("spotify:track:user-picked-this"));

        Assert.True(harness.Stopped);
        Assert.Contains("spotify:track:user-picked-this", harness.State.LastReason);
        Assert.Contains("isn't in the radio", harness.State.LastReason);
    }

    [Fact]
    public void Says_why_it_stopped_after_silence()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song, Segment("ep1") });

        harness.Tick(Playing(song, 20000, SongMs));
        harness.Wait(9).Tick(Silent);
        harness.Wait(TimeSpan.FromMilliseconds(RadioTuning.DEAD_AIR_TIMEOUT_MS + 1000)).Tick(Silent);

        Assert.True(harness.Stopped);
        Assert.Contains("nothing playing", harness.State.LastReason);
    }

    [Fact]
    public void Says_an_item_played_through_when_Spotify_moves_on_past_the_run()
    {
        var song = Song("a");
        var podcast = Segment("ep1");
        var harness = new RadioHarness(new[] { song, podcast });

        PlayThrough(harness, song, SongMs, stopShortMs: 4000);
        harness.Wait(5).Tick(Foreign("spotify:track:spotify-picked-this"));

        Assert.Equal(podcast.PlayUri, harness.ActiveUri);
        Assert.Contains("played through", harness.State.LastReason);
        Assert.Contains("spotify:track:spotify-picked-this", harness.State.LastReason);
    }

    [Fact]
    public void Says_Next_was_pressed_on_a_manual_skip()
    {
        var harness = new RadioHarness(new[] { Song("a"), Song("b") });

        harness.Skip();

        Assert.Equal("Next pressed", harness.State.LastReason);
    }

    [Fact]
    public void Says_the_radio_ran_out()
    {
        var song = Song("a");
        var harness = new RadioHarness(new[] { song });

        PlayThrough(harness, song, SongMs, stopShortMs: 1000);
        harness.Wait(2).Tick(Paused(song, SongMs, SongMs));

        Assert.True(harness.Stopped);
        Assert.Contains("end of the radio", harness.State.LastReason);
    }

    #endregion
}
