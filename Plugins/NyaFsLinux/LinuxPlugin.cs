using NyaFs.Processor.Scripting;
using System;

namespace NyaFsLinux
{
    public class LinuxPlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description =>
            "Linux users/groups/hashes commands: lsusers, lshashes, passwd, mkpasswd, findpasswd, " +
            "useradd/usermod/userdel, groupadd/groupdel/groupmod and adduser.";

        public LinuxPlugin() : base("linux")
        {

        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[] {
                new Commands.LsUsers(),
                new Commands.LsHashes(),
                new Commands.Passwd(),
                new Commands.Mkpasswd(),
                new Commands.FindPasswd(),
                new Commands.UserAdd(),
                new Commands.Usermod(),
                new Commands.UserDel(),
                new Commands.GroupAdd(),
                new Commands.GroupDel(),
                new Commands.AddUser(),
                new Commands.GroupMod()
            };
        }
    }
}
