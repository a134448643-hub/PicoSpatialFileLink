using System;
using System.Collections;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace PicoSpatialFileLink.Core
{
    public static class SimpleJson
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        }

        public static string Serialize(object value)
        {
            return CreateSerializer().Serialize(value);
        }

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            if (string.IsNullOrEmpty(json)) return new Dictionary<string, object>();
            try
            {
                var obj = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
                return obj ?? new Dictionary<string, object>();
            }
            catch
            {
                return new Dictionary<string, object>();
            }
        }

        public static string GetString(Dictionary<string, object> dict, string key, string fallback)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return fallback;
            return Convert.ToString(val);
        }

        public static int GetInt(Dictionary<string, object> dict, string key, int fallback)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return fallback;
            try { return Convert.ToInt32(val); } catch { return fallback; }
        }

        public static long GetLong(Dictionary<string, object> dict, string key, long fallback)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return fallback;
            try { return Convert.ToInt64(val); } catch { return fallback; }
        }

        public static bool GetBool(Dictionary<string, object> dict, string key, bool fallback)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return fallback;
            try { return Convert.ToBoolean(val); } catch { return fallback; }
        }

        public static List<object> GetList(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return new List<object>();
            var arr = val as object[];
            if (arr != null) return new List<object>(arr);
            var list = val as ArrayList;
            if (list != null)
            {
                var res = new List<object>(list.Count);
                for (int i = 0; i < list.Count; i++) res.Add(list[i]);
                return res;
            }
            var generic = val as IEnumerable;
            if (generic != null && !(val is string))
            {
                var res = new List<object>();
                foreach (var item in generic) res.Add(item);
                return res;
            }
            return new List<object>();
        }

        public static List<string> GetStringList(Dictionary<string, object> dict, string key)
        {
            var raw = GetList(dict, key);
            var res = new List<string>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i] != null)
                {
                    string s = Convert.ToString(raw[i]);
                    if (!string.IsNullOrEmpty(s)) res.Add(s);
                }
            }
            return res;
        }
    }
}
