using System;
using System.Collections.Generic;
using System.Linq;

namespace TJAPlayer3
{
    /// <summary>
    /// HBSCROLL(#HBSCROLL/#BMSCROLL)の座標計算
    /// </summary>
    /// <remarks>
    /// Tatelier(HBScrollDrawDataControl)と同じく、太鼓さん次郎(ver2.92)の計算方法に合わせている。
    /// ・BPM区間はBPMCHANGEの記述順に並べた1本のリストとして扱う
    ///   (譜面分岐がある場合は共通部分+最初に書かれた分岐のBPMCHANGEのみ。CBPM.bHBScroll対象)。
    /// ・ある時刻が属する区間は「開始時刻がその時刻以下である区間のうち、リスト上で最後のもの」
    ///   (マイナスBPMで時刻が逆行していても、区間の終了時刻は見ない)。
    /// ・音符の位置 = (現在の区間の残り時間×現在の区間のBPM + 間の各区間の長さ×BPM
    ///   + 音符の区間の経過時間×音符の区間のBPM) × 音符の#SCROLL。
    ///   ただし「音符の区間が先頭」「現在の区間が最後」「次の区間の開始時刻が音符の時刻より後」
    ///   のいずれかの場合は、(音符の時刻-現在時刻)×音符の区間のBPM×#SCROLL で求める。
    /// ・#DELAYはBPM区間とは別に管理する。DELAY中は現在時刻をDELAY開始時刻で止め(譜面が停止する)、
    ///   現在時刻から音符の時刻までの間にあるDELAYの分(DELAYの長さ×その時点のBPM×#SCROLL)を差し引く。
    ///   負の#DELAYは停止・差し引きの対象にしない。
    /// ・#BMSCROLLの場合は#SCROLLを無視する(呼び出し側で1倍を渡す)。
    /// ・座標は区間ごとに太鼓さん次郎の画面上(1小節=420px)で整数へ切り捨ててから足し合わせる。
    /// 時刻はすべてOFFSET適用前の譜面上の時刻(CBPM.bpm_hb_time / CChip.dbHBScrollTime)。HBSCROLL譜面では太鼓さん次郎方式の時刻(CTaikojiroTime)。
    /// </remarks>
    internal class CHBScroll
    {
        /// <summary>
        /// 現在時刻の情報
        /// </summary>
        public struct STカメラ
        {
            /// <summary>
            /// 現在時刻が属するBPM区間のインデックス
            /// </summary>
            public int n区間;

            /// <summary>
            /// 座標計算に使う現在時刻(ms)。#DELAY中はDELAY開始時刻で止まる。
            /// </summary>
            public double db時刻;

            /// <summary>
            /// 開始時刻が現在時刻以上である最初の#DELAYのインデックス(フレームごとに1回求める)
            /// </summary>
            public int nDelay開始;
        }

        class C区間
        {
            public int nIndex;
            public double db開始時刻;
            public double dbBPM;
        }

        class CDelay
        {
            public double db開始時刻;
            public double db長さ;
            public double dbBPM;
        }

        /// <summary>
        /// 太鼓さん次郎の1小節の幅(px)。座標の切り捨てはこの幅の画面上で行う。
        /// </summary>
        const double TaikojiroMeasureWidth = 420;

        /// <summary>
        /// TJAPlayer3の1小節の幅(px、#SCROLL×スクロール速度が1倍のとき)。
        /// 従来のHBSCROLL計算(3 * 0.8335 * NOTE_GAP(25) * 16分音符16個)と同じ値。
        /// </summary>
        public const double MeasureWidth = 3 * 0.8335 * 25 * 16;

        /// <summary>
        /// 座標が範囲外になった場合の値(画面外)
        /// </summary>
        public const int OutOfRangePoint = 1000000;

        /// <summary>
        /// 範囲外判定用(座標計算の途中で桁あふれしたことを示す)
        /// </summary>
        const long Overflow = long.MinValue;

        readonly List<C区間> list区間 = new List<C区間>();

        /// <summary>
        /// #DELAYのリスト(長さが正のもののみ、開始時刻順)
        /// </summary>
        readonly List<CDelay> listDelay = new List<CDelay>();

        /// <summary>
        /// 区間ごとの座標(太鼓さん次郎の画面上で切り捨て済み)の累積。倍率ごとに作る。
        /// </summary>
        class C累積
        {
            public long[] Point;
            public int[] OverflowCount;

            /// <summary>
            /// #DELAYの差し引き分の累積 (DelayPoint[k] = 0〜k-1番目のDELAYの分の合計)。
            /// 音符ごとに毎フレームDELAYを1つずつ足すと、DELAYの多い譜面で重くなるため。
            /// </summary>
            public long[] DelayPoint;
            public int[] DelayOverflowCount;
        }

        readonly Dictionary<double, C累積> dic累積 = new Dictionary<double, C累積>();

        /// <summary>
        /// #SCROLLの種類が非常に多い譜面でメモリを使いすぎないよう、キャッシュの上限を設ける
        /// </summary>
        const int n累積キャッシュ上限 = 256;

        /// <summary>
        /// 譜面のHBSCROLL計算データを取得する(譜面ごとに1回だけ構築する)
        /// </summary>
        public static CHBScroll Get(CDTX dtx)
        {
            if (dtx.HBScrollキャッシュ == null)
            {
                dtx.HBScrollキャッシュ = new CHBScroll(dtx);
            }
            return dtx.HBScrollキャッシュ;
        }

        CHBScroll(CDTX dtx)
        {
            // BPM区間(記述順)
            if (dtx.listBPM != null)
            {
                foreach (var bpm in dtx.listBPM.Values.Where(v => v.bHBScroll対象).OrderBy(v => v.n内部番号))
                {
                    list区間.Add(new C区間()
                    {
                        nIndex = list区間.Count,
                        db開始時刻 = bpm.bpm_hb_time,
                        dbBPM = bpm.dbBPM値,
                    });
                }
            }

            // #DELAY(長さが正のもののみ停止・差し引きの対象)
            if (dtx.listDELAY != null)
            {
                foreach (var delay in dtx.listDELAY.Values.Where(v => v.bHBScroll対象).OrderBy(v => v.n内部番号))
                {
                    if (delay.nDELAY値 <= 0)
                    {
                        continue;
                    }

                    // DELAYの開始時刻以前で最後のBPMCHANGEのBPMを使う(太鼓さん次郎と同じ)
                    // HBSCROLL譜面(太鼓さん次郎方式の時刻)では、DELAYの間にBPMCHANGEがある場合
                    // DELAYの開始時刻をその時刻へずらす(太鼓さん次郎と同じ)
                    double start = delay.delay_start_time;
                    double bpm = list区間.Count > 0 ? list区間[0].dbBPM : delay.delay_bpm;
                    foreach (var item in list区間)
                    {
                        if (dtx.bHBScroll譜面
                            && start <= item.db開始時刻 && item.db開始時刻 <= start + delay.nDELAY値)
                        {
                            start = item.db開始時刻;
                        }
                        if (item.db開始時刻 <= start)
                        {
                            bpm = item.dbBPM;
                        }
                    }

                    listDelay.Add(new CDelay()
                    {
                        db開始時刻 = start,
                        db長さ = delay.nDELAY値,
                        dbBPM = bpm,
                    });
                }
                listDelay.Sort((a, b) => a.db開始時刻.CompareTo(b.db開始時刻));
            }
        }

        /// <summary>
        /// 指定時刻が属する区間のインデックスを取得する
        /// (開始時刻が指定時刻以下である区間のうち、リスト上で最後のもの。無ければ0)
        /// </summary>
        int GetIndex(double time)
        {
            for (int i = list区間.Count - 1; i >= 0; i--)
            {
                if (list区間[i].db開始時刻 <= time)
                {
                    return i;
                }
            }
            return 0;
        }

        /// <summary>
        /// 現在時刻の情報を取得する
        /// </summary>
        /// <param name="dtx">譜面</param>
        /// <param name="n現在時刻ms">演奏時刻(演奏速度適用後、チップのn発声時刻msと同じ基準)</param>
        public STカメラ GetCamera(CDTX dtx, double n現在時刻ms)
        {
            double now = n現在時刻ms - dtx.nHBScroll時刻オフセット;

            // #DELAY中はDELAY開始時刻で止める
            foreach (var delay in listDelay)
            {
                if (delay.db開始時刻 <= now
                    && now <= delay.db開始時刻 + delay.db長さ)
                {
                    now = delay.db開始時刻;
                }
            }

            return new STカメラ()
            {
                n区間 = GetIndex(now),
                db時刻 = now,
                nDelay開始 = LowerBoundDelay(now),
            };
        }

        /// <summary>
        /// 区間の(時間×BPM)による座標を、太鼓さん次郎の画面上の座標(1小節=420px)で求め、
        /// 0方向へ整数に切り捨てる。32bit整数の範囲外の場合はOverflowを返す。
        /// </summary>
        static long GetTerm(double ms, double bpm, double scale)
        {
            double value = ms * bpm / 240000.0 * TaikojiroMeasureWidth * scale;
            if (double.IsNaN(value)
                || value >= 2147483648.0
                || value <= -2147483649.0)
            {
                return Overflow;
            }
            return (long)value;
        }

        C累積 Get累積(double scale)
        {
            if (!dic累積.TryGetValue(scale, out var prefix))
            {
                if (dic累積.Count >= n累積キャッシュ上限)
                {
                    dic累積.Clear();
                }

                prefix = new C累積()
                {
                    Point = new long[list区間.Count],
                    OverflowCount = new int[list区間.Count],
                };
                for (int i = 1; i < list区間.Count; i++)
                {
                    var prev = list区間[i - 1];
                    long term = GetTerm(list区間[i].db開始時刻 - prev.db開始時刻, prev.dbBPM, scale);
                    bool overflow = term == Overflow;
                    prefix.Point[i] = prefix.Point[i - 1] + (overflow ? 0 : term);
                    prefix.OverflowCount[i] = prefix.OverflowCount[i - 1] + (overflow ? 1 : 0);
                }

                prefix.DelayPoint = new long[listDelay.Count + 1];
                prefix.DelayOverflowCount = new int[listDelay.Count + 1];
                for (int i = 0; i < listDelay.Count; i++)
                {
                    long term = GetTerm(listDelay[i].db長さ, listDelay[i].dbBPM, scale);
                    bool overflow = term == Overflow;
                    prefix.DelayPoint[i + 1] = prefix.DelayPoint[i] + (overflow ? 0 : term);
                    prefix.DelayOverflowCount[i + 1] = prefix.DelayOverflowCount[i] + (overflow ? 1 : 0);
                }
                dic累積[scale] = prefix;
            }
            return prefix;
        }

        /// <summary>
        /// 判定枠から見た、指定時刻の音符等の座標(px)を取得する
        /// </summary>
        /// <param name="time">音符等の時刻(ms、CChip.dbHBScrollTime)</param>
        /// <param name="n区間キャッシュ">音符等が属する区間のキャッシュ(-1なら計算して格納する)</param>
        /// <param name="camera">現在時刻の情報</param>
        /// <param name="scale">#SCROLL×スクロール速度(1.0で等倍)</param>
        public int GetDistance(double time, ref int n区間キャッシュ, STカメラ camera, double scale)
        {
            if (list区間.Count == 0)
            {
                return 0;
            }

            if (n区間キャッシュ < 0 || n区間キャッシュ >= list区間.Count)
            {
                n区間キャッシュ = GetIndex(time);
            }
            var item = list区間[n区間キャッシュ];

            long result;
            int nextIndex = camera.n区間 + 1;
            if (item.nIndex != 0
                && nextIndex < list区間.Count
                && list区間[nextIndex].db開始時刻 <= time)
            {
                var prefix = Get累積(scale);
                long first = GetTerm(list区間[nextIndex].db開始時刻 - camera.db時刻, list区間[camera.n区間].dbBPM, scale);
                long last = GetTerm(time - item.db開始時刻, item.dbBPM, scale);

                if (first == Overflow
                    || last == Overflow
                    || prefix.OverflowCount[item.nIndex] != prefix.OverflowCount[nextIndex])
                {
                    result = Overflow;
                }
                else
                {
                    result = first + (prefix.Point[item.nIndex] - prefix.Point[nextIndex]) + last;
                }
            }
            else
            {
                result = GetTerm(time - camera.db時刻, item.dbBPM, scale);
            }

            // 現在時刻から音符の時刻までの間にあるDELAYの分を差し引く
            // (開始時刻が 現在時刻以上・音符の時刻以下 のDELAY。累積和で求める)
            if (result != Overflow && listDelay.Count > 0)
            {
                int lo = camera.nDelay開始;
                int hi = UpperBoundDelay(time);
                if (lo < hi)
                {
                    var prefix = Get累積(scale);
                    if (prefix.DelayOverflowCount[hi] != prefix.DelayOverflowCount[lo])
                        result = Overflow;
                    else
                        result -= prefix.DelayPoint[hi] - prefix.DelayPoint[lo];
                }
            }

            if (result == Overflow
                || result < int.MinValue
                || int.MaxValue < result)
            {
                return OutOfRangePoint;
            }

            // 画面から十分離れた座標は丸める(連打の胴体などで向きが変わらないよう符号は保つ)
            double point = result * MeasureWidth / TaikojiroMeasureWidth;
            point = Math.Max(-OutOfRangePoint, Math.Min(OutOfRangePoint, point));
            return (int)point;
        }

        /// <summary>
        /// 開始時刻が指定時刻より後である最初の#DELAYのインデックス
        /// </summary>
        int UpperBoundDelay(double time)
        {
            int lo = 0, hi = listDelay.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (listDelay[mid].db開始時刻 <= time)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// 開始時刻が指定時刻以上である最初の#DELAYのインデックス
        /// </summary>
        int LowerBoundDelay(double time)
        {
            int lo = 0, hi = listDelay.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (listDelay[mid].db開始時刻 < time)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }
    }
}
